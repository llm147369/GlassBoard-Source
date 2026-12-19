namespace GlassBoard;

public static class GameModeRules
{
	// 游戏模式激活中：进入后所有后台轮询/钩子/截图/视频壁纸静默，退出后恢复。
	public static bool Active;
	public static bool Suppressed(bool manual, bool automatic, bool fullscreen, bool desktop)
	{
		if (!manual)
		{
			if (automatic & fullscreen)
			{
				return !desktop;
			}
			return false;
		}
		return true;
	}
}
