using System;
using System.Threading.Tasks;

namespace GlassBoard;

public sealed class MediaSessionBridge : IDisposable
{
	private readonly bool nativeOnly;

	private readonly bool neteaseOnly;

	public bool UseNative;

	public bool ArtworkOnly;

	private readonly object gate = new object();

	private bool stopped;

	public MediaSessionBridge(bool native = false, bool netease = false)
	{
		nativeOnly = native;
		neteaseOnly = netease;
	}

	// In-process execution: MediaBridgeCore carries the full MediaBridge.ps1 logic,
	// so no PowerShell child process is spawned (saves ~100 MB working set).
	public Task<MediaSnapshot> Send(string command, double seconds = 0.0, string key = null, MediaSnapshot hint = null)
	{
		return Task.Run(() =>
		{
			lock (gate)
			{
				if (stopped)
				{
					return new MediaSnapshot
					{
						Status = "²¥·ÅÆ÷ÒÑ¹Ø±Õ"
					};
				}
				MediaRequest request = new MediaRequest
				{
					Command = command,
					Seconds = seconds,
					Key = key,
					UseNative = UseNative,
					CoverOnly = ArtworkOnly,
					Source = ((hint == null) ? null : hint.Source),
					Title = ((hint == null) ? null : hint.Title),
					Artist = ((hint == null) ? null : hint.Artist),
					Album = ((hint == null) ? null : hint.Album),
					Playing = (hint != null && hint.Playing)
				};
				try
				{
					return MediaBridgeCore.Execute(request);
				}
				catch (Exception ex)
				{
					return new MediaSnapshot
					{
						Status = ex.GetType().Name + "£º" + ex.Message
					};
				}
			}
		});
	}

	public void Dispose()
	{
		stopped = true;
	}
}