using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace GlassBoard;

// In-process replacement for MediaBridge.ps1: same logic, no PowerShell child process.
// GSMTC via WinRT (already referenced); NPSMLib via reflection over lib\NPSMLib.dll.
public static class MediaBridgeCore
{
	private static readonly object gate = new object();

	// ---- NPSMLib (reflection, loaded lazily once) ----
	private static object npsm;
	private static bool nativeTried;
	private static MethodInfo npsmGetSessions;
	private static Type commandsEnum;
	private static Type capsEnum;

	// ---- GSMTC manager (retry every 5s after failure) ----
	private static GlobalSystemMediaTransportControlsSessionManager manager;
	private static string managerError;
	private static DateTime lastManagerAttempt = DateTime.MinValue;

	// ---- cover state persists across requests (mirrors script globals) ----
	private static string lastCoverKey = "";
	private static string cover = "";
	private static DateTime lastCoverAttempt = DateTime.MinValue;
	private static string coverStatus = "Not supplied";

	private static readonly Regex blockRegex = new Regex("(msedge|chrome|firefox|opera|brave|qqbrowser|360se|360chrome|sogou|iexplore|maxthon|thorium|vivaldi|lbbrowser|2345explorer|bilibili|douyin|iqiyi|youku|tenvideo|qqlive|mgtv|tudou|youtube|netflix|primevideo)", RegexOptions.IgnoreCase);

	private static readonly Regex videoExtRegex = new Regex(@"(?i)\.(mp4|mkv|avi|flv|mov|wmv|m4v|webm|ts|mpg|mpeg|rm|rmvb|3gp|vob|ogv|m2ts)(\W|$)");

	public static MediaSnapshot Execute(MediaRequest request)
	{
		lock (gate)
		{
			try
			{
				EnsureManager();
				if (manager == null)
				{
					throw new InvalidOperationException(managerError ?? "System media session manager unavailable");
				}
				if (request.Command == "diagnose")
				{
					return Diagnose(request);
				}
				if (request.Command == "discover" || (request.Key != null && request.Key.StartsWith("native|")))
				{
					return NativeDirect(request);
				}
				return MainPath(request);
			}
			catch (Exception ex)
			{
				return new MediaSnapshot
				{
					Available = false,
					Status = BaseMessage(ex),
					Cover = ""
				};
			}
		}
	}

	private static string BaseMessage(Exception ex)
	{
		Exception e = ex;
		while (e.InnerException != null)
		{
			e = e.InnerException;
		}
		return e.Message;
	}

	// ---- GSMTC manager lifecycle ----

	private static void EnsureManager()
	{
		if (manager != null)
		{
			return;
		}
		if (DateTime.UtcNow - lastManagerAttempt < TimeSpan.FromSeconds(5.0))
		{
			return; // keep previous error message
		}
		lastManagerAttempt = DateTime.UtcNow;
		try
		{
			for (int attempt = 1; attempt <= 3; attempt++)
			{
				try
				{
					var op = GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
					try
					{
						if (op != null)
						{
							var task = op.AsTask();
							if (!task.Wait(4000))
							{
								throw new TimeoutException("Media operation timed out");
							}
							manager = task.Result;
						}
					}
					finally
					{
						// WinRT IAsyncOperation 用完必须 Close，防止轮询期间持续泄漏
						try
						{
							if (op != null)
							{
								op.Close();
							}
						}
						catch
						{
						}
					}
				}
				catch
				{
				}
				if (manager != null)
				{
					break;
				}
				System.Threading.Thread.Sleep(1200);
			}
			if (manager == null)
			{
				managerError = "System media session manager unavailable (RequestAsync returned null). If this is a reduced/N edition of Windows, install the Media Feature Pack.";
			}
			else
			{
				managerError = null;
			}
		}
		catch (Exception ex)
		{
			managerError = BaseMessage(ex);
		}
	}

	private static T Await<T>(IAsyncOperation<T> op, int timeoutMs = 4000)
	{
		try
		{
			var task = op.AsTask();
			if (!task.Wait(timeoutMs))
			{
				throw new TimeoutException("Media operation timed out");
			}
			return task.Result;
		}
		finally
		{
			// WinRT IAsyncOperation 用完必须 Close，否则每次调用泄漏句柄与内存（内存持续上涨元凶）
			try
			{
				op.Close();
			}
			catch
			{
			}
		}
	}

	// ---- NPSMLib reflection helpers ----

	private static object EnsureNpsm()
	{
		if (npsm != null)
		{
			return npsm;
		}
		if (nativeTried)
		{
			return null;
		}
		nativeTried = true;
		try
		{
			Assembly asm = Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lib", "NPSMLib.dll"));
			Type t = asm.GetType("NPSMLib.NowPlayingSessionManager");
			if (t == null)
			{
				return null;
			}
			npsm = Activator.CreateInstance(t);
			npsmGetSessions = t.GetMethod("GetSessions");
			commandsEnum = asm.GetType("NPSMLib.MediaPlaybackCommands");
			capsEnum = asm.GetType("NPSMLib.MediaPlaybackCapabilities");
		}
		catch
		{
			npsm = null;
		}
		return npsm;
	}

	private static object Invoke(object target, string name)
	{
		MethodInfo m = target.GetType().GetMethod(name);
		return m.Invoke(target, null);
	}

	private static object GetProp(object target, string name)
	{
		PropertyInfo p = target.GetType().GetProperty(name);
		return p == null ? null : p.GetValue(target, null);
	}

	private static string Str(object v)
	{
		if (v == null)
		{
			return null;
		}
		string s = v as string;
		if (s != null)
		{
			return s;
		}
		return Convert.ToString(v);
	}

	private static int CapsOf(object playbackInfo)
	{
		object p = GetProp(playbackInfo, "PlaybackCaps");
		return p == null ? 0 : Convert.ToInt32(p);
	}

	private static object CmdValue(string name)
	{
		return commandsEnum.GetField(name).GetValue(null);
	}

	private static bool SendPlaybackCommand(object data, string enumName)
	{
		MethodInfo m = data.GetType().GetMethod("SendMediaPlaybackCommand");
		return (bool)m.Invoke(data, new object[] { CmdValue(enumName) });
	}

	private static bool SendPositionRequest(object data, TimeSpan position)
	{
		MethodInfo m = data.GetType().GetMethod("SendPlaybackPositionChangeRequest");
		return (bool)m.Invoke(data, new object[] { position });
	}

	// ---- shared native data bag ----

	private sealed class NativeInfo
	{
		public object Data;
		public object Info;
		public object Playback;
		public string Source;
		public string Key;
	}

	private static NativeInfo PickNative(MediaRequest request)
	{
		object npsmLocal = EnsureNpsm();
		if (npsmLocal == null)
		{
			return null;
		}
		NativeInfo selected = null;
		int best = -1;
		foreach (object candidate in (IEnumerable)npsmGetSessions.Invoke(npsmLocal, null))
		{
			try
			{
				object data = Invoke(candidate, "ActivateMediaPlaybackDataSource");
				object info = Invoke(data, "GetMediaObjectInfo");
				if (Str(GetProp(info, "Title")) == null)
				{
					continue;
				}
				string src = "";
				try
				{
					src = Str(Invoke(data, "GetParentApplicationId"));
				}
				catch
				{
				}
				if (src == null)
				{
					src = "pid:" + Convert.ToInt32(GetProp(candidate, "PID"));
				}
				string identity = "native|" + src + "|" + Str(GetProp(info, "Title")) + "|" + Str(GetProp(info, "Artist")) + "|" + Str(GetProp(info, "AlbumTitle"));
				if (request.Command != "discover" && identity != request.Key)
				{
					continue;
				}
				object state = Invoke(data, "GetMediaPlaybackInfo");
				int score = 1;
				if (Str(GetProp(state, "PlaybackState")) == "Playing")
				{
					score += 100;
				}
				if (Regex.IsMatch(src ?? "", "(?i)cloudmusic|qqmusic|spotify|musicbee|foobar|aimp"))
				{
					score += 10;
				}
				if (score > best)
				{
					best = score;
					selected = new NativeInfo
					{
						Data = data,
						Info = info,
						Playback = state,
						Source = src,
						Key = identity
					};
				}
			}
			catch
			{
			}
		}
		return selected;
	}

	private static NativeInfo FindNativeMedia(string source, string title, string artist)
	{
		object npsmLocal = EnsureNpsm();
		if (npsmLocal == null)
		{
			return null;
		}
		try
		{
			foreach (object candidate in (IEnumerable)npsmGetSessions.Invoke(npsmLocal, null))
			{
				try
				{
					object data = Invoke(candidate, "ActivateMediaPlaybackDataSource");
					object info = Invoke(data, "GetMediaObjectInfo");
					string app = Str(Invoke(data, "GetParentApplicationId"));
					bool sameSource = source != null && app != null && app.Equals(source, StringComparison.OrdinalIgnoreCase);
					if (!sameSource && source != null)
					{
						using (System.Diagnostics.Process proc = System.Diagnostics.Process.GetProcessById(Convert.ToInt32(GetProp(candidate, "PID"))))
						{
							string name = proc.ProcessName;
							sameSource = name.Length >= 3 && source.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0;
						}
					}
					string infoTitle = Str(GetProp(info, "Title"));
					bool sameSong = title != null && infoTitle != null && infoTitle == title;
					if (title != null && infoTitle != null && !sameSong)
					{
						continue;
					}
					if (sameSource || (sameSong && artist != null && Str(GetProp(info, "Artist")) == artist))
					{
						return new NativeInfo
						{
							Data = data,
							Info = info,
							Playback = Invoke(data, "GetMediaPlaybackInfo"),
							Source = app,
							Key = "native|" + app + "|" + infoTitle + "|" + Str(GetProp(info, "Artist")) + "|" + Str(GetProp(info, "AlbumTitle"))
						};
					}
				}
				catch
				{
				}
			}
		}
		catch
		{
		}
		return null;
	}

	// ---- command implementations ----

	private static MediaSnapshot Diagnose(MediaRequest request)
	{
		var sb = new System.Text.StringBuilder();
		string diagInfo = "ok";
		try
		{
			if (manager == null)
			{
				diagInfo = "manager-null";
			}
			var all = manager.GetSessions();
			diagInfo = "count=" + all.Count;
			foreach (var candidate in all)
			{
				try
				{
					var pbx = candidate.GetPlaybackInfo();
					string px = null;
					try
					{
						var props = Await(candidate.TryGetMediaPropertiesAsync());
						px = props.Title + " | " + props.Artist;
					}
					catch
					{
					}
					sb.AppendLine(candidate.SourceAppUserModelId + " | " + Convert.ToString(pbx.PlaybackType) + " | " + Convert.ToString(pbx.PlaybackStatus) + " | " + px);
				}
				catch
				{
				}
			}
		}
		catch (Exception ex)
		{
			diagInfo = "error: " + BaseMessage(ex);
		}
		if (sb.Length == 0)
		{
			sb.AppendLine("(no sessions)");
		}
		string head = "[session-enum " + diagInfo + " | OS " + Environment.OSVersion.VersionString + "]";
		return new MediaSnapshot
		{
			Available = false,
			Status = "diagnose",
			Cover = "",
			Value = head + "\n" + sb.ToString().TrimEnd()
		};
	}

	private static MediaSnapshot NativeDirect(MediaRequest request)
	{
		NativeInfo selected = PickNative(request);
		if (selected == null)
		{
			throw new InvalidOperationException("No readable player session found; please start playback in a supported player");
		}
		object data = selected.Data;
		object info = selected.Info;
		object state = selected.Playback;
		string status = "OK";
		switch (request.Command)
		{
			case "toggle":
			{
				string toggleName = "PlayPauseToggle";
				if ((CapsOf(state) & 1024) == 0)
				{
					toggleName = (Str(GetProp(state, "PlaybackState")) == "Playing") ? "Pause" : "Play";
				}
				if (!SendPlaybackCommand(data, toggleName))
				{
					status = "Player did not accept this action";
				}
				break;
			}
			case "previous":
				if (!SendPlaybackCommand(data, "Previous"))
				{
					status = "Player did not accept this action";
				}
				break;
			case "next":
				if (!SendPlaybackCommand(data, "Next"))
				{
					status = "Player did not accept this action";
				}
				break;
		}
		try
		{
			state = Invoke(data, "GetMediaPlaybackInfo");
		}
		catch
		{
		}
		double duration = 0.0, position = 0.0, minimum = 0.0, maximum = 0.0, age = 0.0, rate = 1.0;
		bool canSeek = false;
		string timelineStatus = "Not supplied";
		if (request.Command != "discover")
		{
			try
			{
				object timeline = Invoke(data, "GetMediaTimelineProperties");
				object playback = Invoke(data, "GetMediaPlaybackInfo");
				TimeSpan startTime = (TimeSpan)GetProp(timeline, "StartTime");
				TimeSpan endTime = (TimeSpan)GetProp(timeline, "EndTime");
				TimeSpan pos = (TimeSpan)GetProp(timeline, "Position");
				TimeSpan minSeek = (TimeSpan)GetProp(timeline, "MinSeekTime");
				TimeSpan maxSeek = (TimeSpan)GetProp(timeline, "MaxSeekTime");
				duration = Math.Max(0.0, (endTime - startTime).TotalSeconds);
				position = Math.Max(0.0, (pos - startTime).TotalSeconds);
				minimum = Math.Max(0.0, (minSeek - startTime).TotalSeconds);
				maximum = Math.Min(duration, Math.Max(0.0, (maxSeek - startTime).TotalSeconds));
				if (maximum <= minimum)
				{
					maximum = duration;
				}
				canSeek = (CapsOf(playback) & (int)capsEnum.GetField("PlaybackPosition").GetValue(null)) != 0 && duration > 0.0;
				double pr = Convert.ToDouble(GetProp(playback, "PlaybackRate") ?? 0.0);
				if (pr > 0.0)
				{
					rate = pr;
				}
				try
				{
					DateTime posSet = (DateTime)GetProp(timeline, "PositionSetFileTime");
					if (posSet.Year > 2000)
					{
						age = Math.Max(0.0, Math.Min(86400.0, (DateTime.UtcNow - posSet.ToUniversalTime()).TotalSeconds));
					}
				}
				catch
				{
				}
				timelineStatus = duration > 0.0 ? "OK" : "Not supplied";
			}
			catch (Exception ex)
			{
				timelineStatus = BaseMessage(ex);
			}
		}
		if (request.Command == "seek")
		{
			if (!canSeek)
			{
				status = "Player did not accept this action";
			}
			else
			{
				double seconds = Math.Max(minimum, Math.Min(maximum, request.Seconds));
				TimeSpan startTime = (TimeSpan)GetProp(Invoke(data, "GetMediaTimelineProperties"), "StartTime");
				if (SendPositionRequest(data, TimeSpan.FromTicks(startTime.Ticks + (long)(seconds * 10000000.0))))
				{
					position = seconds;
					age = 0.0;
				}
				else
				{
					status = "Player did not accept this action";
				}
			}
		}
		string coverBase64 = "";
		string coverResultStatus = "Not supplied";
		if (request.Command != "seek")
		{
			try
			{
				Stream stream = (Stream)Invoke(data, "GetThumbnailStream");
				if (stream != null && stream.Length > 0 && stream.Length <= 8388608)
				{
					using (stream)
					{
						using (var memory = new MemoryStream())
						{
							stream.CopyTo(memory);
							coverBase64 = Convert.ToBase64String(memory.ToArray());
						}
					}
					coverResultStatus = "NPSMLib thumbnail";
				}
			}
			catch (Exception ex)
			{
				coverResultStatus = "NPSMLib thumbnail: " + BaseMessage(ex);
			}
		}
		string backend = request.Command == "discover" ? "NPSMLib direct" : "NPSMLib isolated";
		int caps = CapsOf(state);
		return new MediaSnapshot
		{
			Available = true,
			Status = status,
			Key = request.Key,
			Source = selected.Source,
			Title = Str(GetProp(info, "Title")),
			Artist = Str(GetProp(info, "Artist")),
			Album = Str(GetProp(info, "AlbumTitle")),
			Duration = duration,
			Position = position,
			MinSeek = minimum,
			MaxSeek = maximum,
			Age = age,
			Rate = rate,
			CanSeek = canSeek,
			Cover = coverBase64,
			CoverStatus = coverResultStatus,
			TimelineStatus = timelineStatus,
			Backend = backend,
			CanToggle = (caps & 1027) != 0,
			CanPrevious = (caps & 128) != 0,
			CanNext = (caps & 64) != 0
		};
	}

	private static GlobalSystemMediaTransportControlsSession SelectSession()
	{
		GlobalSystemMediaTransportControlsSession session = null;
		try
		{
			var current = manager.GetCurrentSession();
			if (current != null)
			{
				var pb0 = current.GetPlaybackInfo();
				string t0 = Convert.ToString(pb0.PlaybackType);
				if ((t0 == "Music" || t0 == "Unknown" || t0 == "") && !blockRegex.IsMatch(current.SourceAppUserModelId ?? "") && Convert.ToString(pb0.PlaybackStatus) == "Playing")
				{
					session = current;
				}
			}
		}
		catch
		{
		}
		if (session == null)
		{
			try
			{
				foreach (var candidate in manager.GetSessions())
				{
					try
					{
						var pb = candidate.GetPlaybackInfo();
						string pbType = Convert.ToString(pb.PlaybackType);
						if (pbType == "Video" || pbType == "Image")
						{
							continue;
						}
						if (blockRegex.IsMatch(candidate.SourceAppUserModelId ?? ""))
						{
							continue;
						}
						if (Convert.ToString(pb.PlaybackStatus) == "Playing")
						{
							session = candidate;
							break;
						}
						if (session == null)
						{
							session = candidate;
						}
					}
					catch
					{
					}
				}
			}
			catch
			{
			}
		}
		if (session != null)
		{
			try
			{
				var selProps = Await(session.TryGetMediaPropertiesAsync());
				if (videoExtRegex.IsMatch(selProps.Title ?? ""))
				{
					session = null;
				}
			}
			catch
			{
			}
		}
		return session;
	}

	private sealed class TimelineSafe
	{
		public TimeSpan StartTime;
		public TimeSpan EndTime;
		public TimeSpan Position;
		public TimeSpan MinSeekTime;
		public TimeSpan MaxSeekTime;
		public DateTimeOffset LastUpdatedTime = DateTimeOffset.UtcNow;
		public string Error;
	}

	private static TimelineSafe GetTimelineSafely(GlobalSystemMediaTransportControlsSession session, bool coverOnly)
	{
		if (coverOnly)
		{
			return new TimelineSafe();
		}
		try
		{
			var tl = session.GetTimelineProperties();
			return new TimelineSafe
			{
				StartTime = tl.StartTime,
				EndTime = tl.EndTime,
				Position = tl.Position,
				MinSeekTime = tl.MinSeekTime,
				MaxSeekTime = tl.MaxSeekTime,
				LastUpdatedTime = tl.LastUpdatedTime
			};
		}
		catch (Exception ex)
		{
			return new TimelineSafe
			{
				Error = BaseMessage(ex)
			};
		}
	}

	private static MediaSnapshot MainPath(MediaRequest request)
	{
		var session = SelectSession();
		if (session == null)
		{
			lastCoverKey = "";
			cover = "";
			return new MediaSnapshot
			{
				Available = false,
				Status = "Start playback in your music app",
				Cover = ""
			};
		}
		bool result = true;
		GlobalSystemMediaTransportControlsSessionMediaProperties properties = null;
		string metadataStatus = "OK";
		try
		{
			properties = Await(session.TryGetMediaPropertiesAsync());
		}
		catch
		{
			try
			{
				properties = Await(session.TryGetMediaPropertiesAsync());
				metadataStatus = "OK";
			}
			catch (Exception ex)
			{
				metadataStatus = BaseMessage(ex);
			}
		}
		if (properties == null)
		{
			lastCoverKey = "";
			cover = "";
			return new MediaSnapshot
			{
				Available = false,
				Status = "Media properties unavailable: " + metadataStatus,
				Cover = ""
			};
		}
		string key = session.SourceAppUserModelId + "|" + properties.Title + "|" + properties.Artist + "|" + properties.AlbumTitle;
		var playback = session.GetPlaybackInfo();
		TimelineSafe timeline = GetTimelineSafely(session, request.CoverOnly);
		double duration = Math.Max(0.0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
		double minimum = Math.Max(0.0, (timeline.MinSeekTime - timeline.StartTime).TotalSeconds);
		double maximum = Math.Min(duration, Math.Max(0.0, (timeline.MaxSeekTime - timeline.StartTime).TotalSeconds));
		if (maximum <= minimum)
		{
			maximum = duration;
		}
		double rate = 1.0;
		if (playback.PlaybackRate != null)
		{
			rate = (double)playback.PlaybackRate;
		}
		double age = 0.0;
		try
		{
			if (timeline.LastUpdatedTime.Year > 2000)
			{
				age = Math.Max(0.0, Math.Min(86400.0, (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds));
			}
		}
		catch
		{
		}
		NativeInfo native = null;
		string backend = "GSMTC";
		if (request.UseNative && (duration <= 0.0 || playback.Controls == null || !playback.Controls.IsPlaybackPositionEnabled || request.Command == "cover" || request.Command == "seek" || string.IsNullOrEmpty(cover)))
		{
			native = FindNativeMedia(session.SourceAppUserModelId, properties.Title, properties.Artist);
		}
		bool nativeSeek = false;
		if (native != null)
		{
			try
			{
				object nativeTimeline = Invoke(native.Data, "GetMediaTimelineProperties");
				object nativePlayback = Invoke(native.Data, "GetMediaPlaybackInfo");
				TimeSpan nStart = (TimeSpan)GetProp(nativeTimeline, "StartTime");
				TimeSpan nEnd = (TimeSpan)GetProp(nativeTimeline, "EndTime");
				double nativeDuration = Math.Max(0.0, (nEnd - nStart).TotalSeconds);
				nativeSeek = (CapsOf(nativePlayback) & (int)capsEnum.GetField("PlaybackPosition").GetValue(null)) != 0 && nativeDuration > 0.0;
				if (nativeDuration > 0.0 && (duration <= 0.0 || (playback.Controls != null && !playback.Controls.IsPlaybackPositionEnabled && nativeSeek)))
				{
					backend = "NPSMLib";
					duration = nativeDuration;
					TimeSpan nPos = (TimeSpan)GetProp(nativeTimeline, "Position");
					TimeSpan nMin = (TimeSpan)GetProp(nativeTimeline, "MinSeekTime");
					TimeSpan nMax = (TimeSpan)GetProp(nativeTimeline, "MaxSeekTime");
					minimum = Math.Max(0.0, (nMin - nStart).TotalSeconds);
					maximum = Math.Min(duration, Math.Max(0.0, (nMax - nStart).TotalSeconds));
					if (maximum <= minimum)
					{
						maximum = duration;
					}
					age = 0.0;
					try
					{
						DateTime posSet = (DateTime)GetProp(nativeTimeline, "PositionSetFileTime");
						if (posSet.Year > 2000)
						{
							age = Math.Max(0.0, Math.Min(86400.0, (DateTime.UtcNow - posSet.ToUniversalTime()).TotalSeconds));
						}
					}
					catch
					{
					}
					timeline = new TimelineSafe
					{
						StartTime = nStart,
						EndTime = nEnd,
						Position = nPos,
						MinSeekTime = nMin,
						MaxSeekTime = nMax
					};
				}
			}
			catch
			{
				nativeSeek = false;
			}
		}
		double seconds = 0.0;
		switch (request.Command)
		{
			case "toggle":
				result = Await(session.TryTogglePlayPauseAsync(), 4000);
				break;
			case "previous":
				result = Await(session.TrySkipPreviousAsync(), 4000);
				break;
			case "next":
				result = Await(session.TrySkipNextAsync(), 4000);
				break;
			case "seek":
			{
				bool seekFailed = false;
				if (request.Key != null)
				{
					string reqSource = request.Key.Split('|')[0];
					string curSource = key.Split('|')[0];
					if (reqSource != curSource)
					{
						result = false;
						seekFailed = true;
					}
				}
				if (seekFailed)
				{
					// rejected
				}
				else if (duration <= 0.0 || (playback.Controls != null && !playback.Controls.IsPlaybackPositionEnabled && !nativeSeek))
				{
					result = false;
				}
				else
				{
					seconds = Math.Max(minimum, Math.Min(maximum, request.Seconds));
					long ticks = timeline.StartTime.Ticks + (long)(seconds * 10000000.0);
					if (backend == "NPSMLib")
					{
						result = SendPositionRequest(native.Data, TimeSpan.FromTicks(ticks));
					}
					else
					{
						try
						{
							result = Await(session.TryChangePlaybackPositionAsync(ticks), 4000);
						}
						catch
						{
							result = false;
						}
						if (!result && nativeSeek)
						{
							result = SendPositionRequest(native.Data, TimeSpan.FromTicks(ticks));
						}
					}
				}
				break;
			}
		}
		if (request.Command == "toggle" || request.Command == "previous" || request.Command == "next")
		{
			native = null;
			nativeSeek = false;
			backend = "GSMTC";
			playback = session.GetPlaybackInfo();
			timeline = GetTimelineSafely(session, request.CoverOnly);
			try
			{
				properties = Await(session.TryGetMediaPropertiesAsync());
				metadataStatus = "OK";
			}
			catch (Exception ex)
			{
				metadataStatus = BaseMessage(ex);
			}
			key = session.SourceAppUserModelId + "|" + properties.Title + "|" + properties.Artist + "|" + properties.AlbumTitle;
			duration = Math.Max(0.0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
			minimum = Math.Max(0.0, (timeline.MinSeekTime - timeline.StartTime).TotalSeconds);
			maximum = Math.Min(duration, Math.Max(0.0, (timeline.MaxSeekTime - timeline.StartTime).TotalSeconds));
			if (maximum <= minimum)
			{
				maximum = duration;
			}
			age = 0.0;
			try
			{
				age = Math.Max(0.0, Math.Min(86400.0, (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds));
			}
			catch
			{
			}
		}
		double position = Math.Max(0.0, (timeline.Position - timeline.StartTime).TotalSeconds);
		if (request.Command == "seek" && result)
		{
			position = seconds;
			age = 0.0;
		}
		string newCover = "";
		if (lastCoverKey != key)
		{
			cover = "";
			lastCoverAttempt = DateTime.MinValue;
			coverStatus = "Not supplied";
			lastCoverKey = key;
		}
		if (request.Command == "cover")
		{
			lastCoverAttempt = DateTime.UtcNow;
			byte[] bytes = null;
			if (properties.Thumbnail != null)
			{
				IRandomAccessStreamWithContentType winStream = null;
				DataReader reader = null;
				try
				{
					winStream = Await(properties.Thumbnail.OpenReadAsync(), 8000);
					if (winStream.Size > 0 && winStream.Size <= 8388608)
					{
						reader = new DataReader(winStream.GetInputStreamAt(0));
						uint loaded = Await(reader.LoadAsync((uint)winStream.Size), 8000);
						bytes = new byte[loaded];
						reader.ReadBytes(bytes);
						coverStatus = "GSMTC thumbnail";
					}
				}
				catch (Exception ex)
				{
					coverStatus = "GSMTC thumbnail: " + BaseMessage(ex);
				}
				finally
				{
					if (reader != null)
					{
						reader.Dispose();
					}
					if (winStream != null)
					{
						winStream.Dispose();
					}
				}
			}
			if ((bytes == null || bytes.Length == 0) && native != null)
			{
				try
				{
					Stream nativeStream = (Stream)Invoke(native.Data, "GetThumbnailStream");
					if (nativeStream != null && nativeStream.Length > 0 && nativeStream.Length <= 8388608)
					{
						using (nativeStream)
						{
							using (var memory = new MemoryStream())
							{
								nativeStream.CopyTo(memory);
								bytes = memory.ToArray();
							}
						}
						coverStatus = "NPSMLib thumbnail";
					}
				}
				catch (Exception ex)
				{
					coverStatus = "NPSMLib thumbnail: " + BaseMessage(ex);
				}
			}
			if (bytes != null && bytes.Length > 0)
			{
				string nextCover = Convert.ToBase64String(bytes);
				if (nextCover != cover || request.Command == "cover")
				{
					cover = nextCover;
					newCover = cover;
				}
			}
		}
		if (request.Command == "cover" && string.IsNullOrEmpty(newCover))
		{
			newCover = cover;
		}
		return new MediaSnapshot
		{
			Available = true,
			Status = result ? "OK" : "Player did not accept this action",
			Title = properties.Title,
			Artist = properties.Artist,
			Album = properties.AlbumTitle,
			Source = session.SourceAppUserModelId,
			Key = key,
			Cover = newCover,
			Playing = Convert.ToString(playback.PlaybackStatus) == "Playing",
				PlaybackType = Convert.ToString(playback.PlaybackType),
			Position = position,
			Duration = duration,
			Age = age,
			Rate = rate,
			MinSeek = minimum,
			MaxSeek = maximum,
			Backend = backend,
			MetadataStatus = metadataStatus,
			TimelineStatus = timeline.Error != null ? timeline.Error : "OK",
			CoverStatus = coverStatus,
			CanSeek = (((playback.Controls != null && playback.Controls.IsPlaybackPositionEnabled) || nativeSeek) && duration > 0.0),
			CanPrevious = playback.Controls != null && playback.Controls.IsPreviousEnabled,
			CanNext = playback.Controls != null && playback.Controls.IsNextEnabled,
			CanToggle = (playback.Controls != null && playback.Controls.IsPlayEnabled) || (playback.Controls != null && playback.Controls.IsPauseEnabled)
		};
	}
}
