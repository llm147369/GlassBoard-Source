using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace GlassBoard;

/// <summary>
/// 歌词同步控制器：从 IslandWindow 迁出的收起态歌词行状态机
/// （时间线锚点插值 / 无时间线秒表推进 / 逐字高亮 / 行切换动画），
/// 由 IslandWindow 持有，重建收起条后经 Attach 注入控件引用。
/// </summary>
public sealed class LyricsController
{
	private string lastLyricText = "";
	private bool lyricTlDead;
	// 歌词同步锚点：锚定播放器位置 + 本地高精度时钟插值（GSMTC 轮询粒度太粗）
	private double lyricAnchorPos = -1.0;
	private DateTime lyricAnchorUtc = DateTime.MinValue;
	// 暂停冻结的歌词进度（无时间线秒表用；有时间线走 lyricAnchorPos 冻结）
	private double lyricPausedElapsed = 0.0;
	private DateTime lyricStartUtc = DateTime.MinValue;
	private string lastRealTrackKey = "";
	private bool lyricUntrusted;
	private double dispElapsed = -1.0;

	private TextBlock subText;
	private Run doneRun;
	private Run midRun;
	private Run todoRun;
	private readonly Action<FrameworkElement, Action> swapAnim;
	private TranslateTransform lyricShift;
	private double lyricViewportW = 0.0;
	private double lastShiftX = 0.0;
	private string lastMeasuredText = "";
	private double measuredFullW = 0.0;
	private readonly TextBlock measureProbe = new TextBlock();

	public LyricsController(Action<FrameworkElement, Action> swapAnim)
	{
		this.swapAnim = swapAnim;
	}

	/// <summary>RebuildCollapsed 重建收起条后绑定歌词行控件。</summary>
	public void Attach(TextBlock subText, Run done, Run mid, Run todo, TranslateTransform shift, double viewportW)
	{
		this.subText = subText;
		doneRun = done;
		midRun = mid;
		todoRun = todo;
		lyricShift = shift;
		lyricViewportW = viewportW;
		lastShiftX = 0.0;
		if (shift != null)
		{
			shift.X = 0.0;
		}
		// 宽度探针沿用歌词行字体，保证"已唱字数宽度"测量与渲染一致
		measureProbe.FontSize = subText.FontSize;
		measureProbe.FontWeight = subText.FontWeight;
		measureProbe.FontFamily = subText.FontFamily;
		measureProbe.FontStyle = subText.FontStyle;
		measureProbe.FontStretch = subText.FontStretch;
	}

	/// <summary>title 丢失又恢复（抖动）容错判定：key 是否仍是最近一次真正切歌的曲目。</summary>
	public bool IsLastRealTrack(string key)
	{
		return key == lastRealTrackKey;
	}
	/// <summary>Same-track jitter guard: Title part unchanged means the same song (GSMTC key flapping).</summary>
	public bool IsSameTrackTitle(string title)
	{
		return lastRealTrackKey.Length > 0 && !string.IsNullOrEmpty(title) && lastRealTrackKey.StartsWith(title + "|");
	}


	/// <summary>无时间线秒表模式的歌词年龄（原 RefreshMusic 的 lyricAge 计算）。</summary>
	public double TrackAgeSeconds()
	{
		return (lyricStartUtc == DateTime.MinValue) ? 0.0 : (DateTime.Now - lyricStartUtc).TotalSeconds;
	}

	/// <summary>显示级单调钳制：GSMTC 汇报位置小回跳（<1.5s）视为抖动，钳到上次值防止行/高亮回退闪烁。</summary>
	private double GuardElapsed(double e)
	{
		if (dispElapsed >= 0.0 && e < dispElapsed && e > dispElapsed - 1.5)
		{
			return dispElapsed;
		}
		dispElapsed = e;
		return e;
	}

	/// <summary>真正切歌：重置歌词状态与歌词时钟，重新计时（无时间线播放器用）。</summary>
	public void OnTrackSwitch(MusicEngine M, string key)
	{
		// Same-track jitter tolerance: GSMTC polling intermittently drops Artist or changes key formatting.
		// If the Title part is unchanged, treat it as the same track: only refresh the key, do NOT
		// reset lyric state (this was the per-1-2s flash source).
		if (IsSameTrackTitle(M.Title))
		{
			lastRealTrackKey = key;
			return;
		}
		lastRealTrackKey = key;
		IslandLyrics.Reset(M.Artist, M.Title, M.Album, M.Duration, M.LoadedPath);
		lyricStartUtc = DateTime.Now;
		lyricUntrusted = false;
		lyricAnchorPos = -1.0;
		lyricAnchorUtc = DateTime.MinValue;
		lyricPausedElapsed = 0.0;
		lyricTlDead = false;
		dispElapsed = -1.0;
	}

	/// <summary>暂停/恢复：歌词时钟与播放状态严格同步，消除"恢复后数秒才继续"的滞后。</summary>
	public void OnPlayingChanged(MusicEngine M)
	{
		// 恢复播放：无时间线秒表从冻结点继续（有时间线走 lyricAnchorPos 冻结/重锚定，无需处理）
		if (M.Playing)
		{
			if (M.Duration <= 0 && lyricPausedElapsed > 0.0)
			{
				lyricStartUtc = DateTime.Now.AddSeconds(-lyricPausedElapsed);
			}
			lyricPausedElapsed = 0.0;
		}
		else
		{
			// 暂停：冻结当前进度
			if (M.Duration <= 0)
			{
				lyricPausedElapsed = lyricStartUtc == DateTime.MinValue ? 0.0 : (DateTime.Now - lyricStartUtc).TotalSeconds;
			}
			else
			{
				lyricPausedElapsed = M.Position;
				lyricAnchorPos = M.Position;
				lyricAnchorUtc = DateTime.UtcNow;
			}
		}
	}

	public void Tick(MusicEngine M, IslandOptions O)
	{

		{
			string sub;
			double lyricElapsed = -1.0;
			if (M.Duration > 0 && !lyricTlDead)
			{
				// 播放器发布时间线：位置可信。采??桥接往返约滞后 0.3~0.8s
// （这就是“歌词比音乐慢半秒”的来源），给歌词时钟加 0.5s 提前量补偿??



lyricUntrusted = false;
				// 播放器发布时间线：锚点 + 本地高精度时钟插值（GSMTC 轮询粒度粗，直接读会跳变）。
				// 播放中锚点随本地时钟推进；暂停时冻结在锚点（拖动进度 rawPos 变化即重锚定）。
				DateTime utcNow = DateTime.UtcNow;
				double rawPos = M.Position;
				// 时间线死亡检测：播放中位置连续 6 秒不前进（如汽水音乐 GSMTC 位置长期冻结在 0），
				// 判定时间线不可用，切到本机秒表模式（以冻结位置为起点）推进歌词。
				if (M.Playing && lyricAnchorPos >= 0.0 && Math.Abs(rawPos - lyricAnchorPos) < 0.05 && (utcNow - lyricAnchorUtc).TotalSeconds > 6.0)
				{
					lyricTlDead = true;
					lyricStartUtc = DateTime.Now.AddSeconds(-rawPos);
					lyricPausedElapsed = 0.0;
				}
				if (lyricTlDead)
				{
					lyricElapsed = M.Playing
						? (lyricStartUtc == DateTime.MinValue ? rawPos : (DateTime.Now - lyricStartUtc).TotalSeconds)
						: lyricPausedElapsed;
					lyricElapsed += O.LyricOffset + IslandLyrics.LrcOffsetMs / 1000.0;
					if (lyricElapsed < 0.0)
					{
						lyricElapsed = 0.0;
					}
					lyricElapsed = GuardElapsed(lyricElapsed);
					IslandLyrics.Update(lyricElapsed);
					lyricUntrusted = false;
					if (lyricElapsed < 0.0)
					{
						lyricElapsed = 0.0;
					}
				}
            else
            {
                // Local stopwatch: smooth progress, no live M.Position reads
                double stopwatchPos = M.Playing
                    ? (lyricStartUtc == DateTime.MinValue ? rawPos : (DateTime.Now - lyricStartUtc).TotalSeconds)
                    : lyricPausedElapsed;
                // Seek detection: M.Position drifts >1.5s from stopwatch = seek -> re-anchor
                if (M.Playing && Math.Abs(rawPos - stopwatchPos) > 1.5)
                {
                    lyricStartUtc = DateTime.Now.AddSeconds(-rawPos);
                    stopwatchPos = rawPos;
                }
                // Keep the 6s-stall dead-clock detector fed
                if (lyricAnchorPos < 0.0 || Math.Abs(rawPos - lyricAnchorPos) >= 0.05)
                {
                    lyricAnchorPos = rawPos;
                    lyricAnchorUtc = utcNow;
                }
                lyricElapsed = stopwatchPos + O.LyricOffset + IslandLyrics.LrcOffsetMs / 1000.0;
                if (lyricElapsed < 0.0)
                {
                    lyricElapsed = 0.0;
                }
                lyricElapsed = GuardElapsed(lyricElapsed);
                IslandLyrics.Update(lyricElapsed);
            }
			}
			else if (!lyricUntrusted)
			{
// 无时间线：本机秒表计时，时间精确，不加提前量??



lyricElapsed = M.Playing
					? (lyricStartUtc == DateTime.MinValue ? 0.0 : (DateTime.Now - lyricStartUtc).TotalSeconds)
					: lyricPausedElapsed;
				lyricElapsed += O.LyricOffset + IslandLyrics.LrcOffsetMs / 1000.0;
				if (lyricElapsed < 0.0)
				{
					lyricElapsed = 0.0;
				}
				lyricElapsed = GuardElapsed(lyricElapsed);
				IslandLyrics.Update(lyricElapsed);
			}
			if (lyricUntrusted && M.Duration <= 0)
			{
				sub = string.IsNullOrEmpty(M.Artist) ? "" : M.Artist;
			}
			else
			{
				sub = IslandLyrics.ActiveText;
				if (sub.Length == 0)
				{
					sub = string.IsNullOrEmpty(M.Artist) ? "" : M.Artist;
				}
			}
			// 歌词与歌手都为空时（汽水音乐等不报歌手的播放器 + 歌词尚未到达）显示占位符，
			// 避免歌词行整行空白，用户会误以为歌词功能坏了。
			if (sub.Length == 0)
			{
				sub = "?";
			}
			// 逐字卡拉OK：三 Run（已唱高亮 | 正在唱的字颜色插值 | 未唱普通色）。
			// 逐字时间轴（网易云 yrc）优先，无则按字数均分；位置不可信时整句普通色。
			string doneText = "";
			string midText = "";
			string todoText = sub;
			double midAnimDur = 0.35;
                double midProgress = 0.0;
			if (lyricElapsed >= 0.0 && sub.Length > 0 && sub == IslandLyrics.ActiveText)
			{
				double t0 = IslandLyrics.LineStart;
				double t1 = IslandLyrics.LineEnd;
				if (t0 >= 0.0 && t1 > t0)
				{
					double within = Math.Max(0.0, lyricElapsed - t0);
					List<double> wordTimes = IslandLyrics.ActiveWordTimes;
					int n;
					if (wordTimes != null && wordTimes.Count > 0)
					{
						// 逐字时间轴：最后一个开始时间 <= within 的字为已唱；下一字为正在唱的字
						n = 0;
						for (int i = 0; i < wordTimes.Count && i < sub.Length; i++)
						{
							if (wordTimes[i] <= within)
							{
								n = i + 1;
							}
							else
							{
								break;
							}
						}
						if (n < sub.Length)
						{
							double wordStart = n < wordTimes.Count ? wordTimes[n] : wordTimes[wordTimes.Count - 1];
							double wordEnd = n + 1 < wordTimes.Count ? wordTimes[n + 1] : Math.Max(wordStart + 0.3, t1 - t0);
							midProgress = Math.Max(0.0, Math.Min(1.0, (within - wordStart) / Math.Max(0.15, wordEnd - wordStart)));
							midAnimDur = Math.Max(0.15, Math.Min(1.5, wordEnd - wordStart));
						}
						else
						{
							midProgress = 1.0;
						}
					}
					else
					{
						double frac = Math.Max(0.0, Math.Min(1.0, within / Math.Max(0.5, t1 - t0)));
						double pos = sub.Length * frac;
						n = (int)Math.Floor(pos);
						midProgress = pos - n;
						if (n >= sub.Length)
						{
							n = sub.Length;
							midProgress = 0.0;
						}
					}
					if (n > 0)
					{
						doneText = sub.Substring(0, n);
					}
					if (n < sub.Length)
					{
						midText = sub.Substring(n, 1);
						todoText = sub.Substring(n + 1);
					}
					else
					{
						todoText = "";
					}
				}
			}
			bool lyricLineChanged = sub != lastLyricText;
			if (lyricLineChanged)
			{
				lastLyricText = sub;
			}
			if (doneRun != null && todoRun != null)
			{
				bool midWordChanged = midRun != null && midRun.Text != midText;
				if (doneRun.Text != doneText)
				{
					doneRun.Text = doneText;
				}
				if (midRun != null && midWordChanged)
				{
					midRun.Text = midText;
				}
				if (todoRun.Text != todoText)
				{
					todoRun.Text = todoText;
				}
				// 正在唱的字：颜色在字时长内由普通色渐变到高亮色——动画驱动，
				// 不再每 200ms 手工插值（逐帧步进感就是"变色时字会动"的来源之一）。
				if (midWordChanged && midRun != null && midText.Length > 0)
				{
					Color fromC = LyricBrushColor(todoRun);
					Color toC = LyricBrushColor(doneRun);
					// TextElement.Foreground 是 Brush 类型，ColorAnimation 只能作用于
					// SolidColorBrush.Color（此前直接对 Foreground 播 ColorAnimation 会抛
					// ArgumentException 并中断整帧 UI 更新）。
					SolidColorBrush midBrush = new SolidColorBrush(fromC);
					midRun.Foreground = midBrush;
					midBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(fromC, toC, new Duration(TimeSpan.FromSeconds(midAnimDur)))
					{
						FillBehavior = FillBehavior.HoldEnd
					});
				}
				// 歌词行切换：淡出旧行→换文本→淡入新行，消除整句位置突变的"跳"感。
				if (lyricLineChanged && sub.Length > 0)
				{
					swapAnim(subText, delegate { });
				}
			}
			else
			{
				subText.Inlines.Clear();
				doneRun = new Run(doneText);
				midRun = new Run(midText);
				todoRun = new Run(todoText);
				subText.Inlines.Add(doneRun);
				subText.Inlines.Add(midRun);
				subText.Inlines.Add(todoRun);
			}
			// 收起态歌词横向滚动：整句超过 12 字可视窗时，把"正在唱的字"平移到可视窗 40% 处；
			// 只动 TranslateTransform（150ms EaseOut），无布局与常驻开销；短句(<=12字)不位移、居中显示。
			if (lyricShift != null && subText != null && lyricViewportW > 0.0)
			{
				string fullText = subText.Text;
				if (fullText.Length > 0)
				{
					if (fullText != lastMeasuredText)
					{
						lastMeasuredText = fullText;
						measureProbe.Text = fullText;
						measureProbe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
						measuredFullW = measureProbe.DesiredSize.Width;
					}
					double targetX = 0.0;
					if (measuredFullW > lyricViewportW + 0.5)
					{
                measureProbe.Text = doneText + midText;
                measureProbe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double fullW = measureProbe.DesiredSize.Width;
                measureProbe.Text = midText;
                measureProbe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double midW = measureProbe.DesiredSize.Width;
                double curPos = fullW - midW * (1.0 - midProgress);   // 同一字符串实测，字间无台阶
                double want = curPos - lyricViewportW * 0.4;
						double maxShift = measuredFullW - lyricViewportW;
						if (want > maxShift)
						{
							want = maxShift;
						}
						if (want < 0.0)
						{
							want = 0.0;
						}
						targetX = -want;
					}
					if (Math.Abs(targetX - lastShiftX) > 0.5)
					{
						lastShiftX = targetX;
						DoubleAnimation shiftAnim = new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(150.0));
						lyricShift.BeginAnimation(TranslateTransform.XProperty, shiftAnim);
					}
				}
			}
		}
	}

	private static Color LyricBrushColor(Run run)
	{
		SolidColorBrush b = run.Foreground as SolidColorBrush;
		return b != null ? b.Color : Colors.White;
	}

}
