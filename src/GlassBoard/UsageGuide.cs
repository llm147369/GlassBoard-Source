using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace GlassBoard;

// 设置窗口内的使用说明页。
// 折叠卡片式：默认只显示小节标题，点击标题栏展开/收起正文（各自独立）；搜索命中时自动展开并高亮。
public static class UsageGuide
{
	private sealed class Section
	{
		public string Title;
		public string[] Lines;
		public Border Card;
		public TextBlock TitleBlock;
		public TextBlock ArrowBlock;
		public TextBlock BodyBlock;
		public bool Expanded;
	}

	public static void Build(TabControl tabs)
	{
		Brush accent = Polish.Color("#416AA9");
		Brush cardBrush = new SolidColorBrush(Color.FromRgb(38, 41, 52));
		Brush lineBrush = new SolidColorBrush(Color.FromRgb(58, 62, 76));

		List<Section> sections = new List<Section>();
		ScrollViewer scroll = new ScrollViewer
		{
			VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
		};
		StackPanel content = new StackPanel
		{
			Margin = new Thickness(0.0, 0.0, 6.0, 0.0)
		};
		scroll.Content = content;
		TextBlock noResult = new TextBlock
		{
			Text = "没有找到相关内容",
			FontSize = 14.0,
			Foreground = Brushes.LightGray,
			Visibility = Visibility.Collapsed,
			Margin = new Thickness(4.0, 18.0, 0.0, 0.0)
		};
		content.Children.Add(noResult);

		// 各模块的详细使用说明：标题 + 使用方法（搜索时命中关键字的小节自动展开并高亮）
		(string, string[])[] data = new (string, string[])[]
		{
			("快速开始", new string[]
			{
				"双击 GlassBoard.exe 启动；首次进入设置会自动打开本「使用说明」页，之后不再自动跳转。",
				"建议常驻系统托盘：右键托盘图标可打开面板、进入设置、退出程序等。",
				"开机自启：在「开机启动」页勾选即可随 Windows 自动启动。",
				"首次启动会询问是否导入推荐配置（DefaultConfig.json）：选择使用推荐配置会还原布局与已固定图标；点「稍后再说」则自动导入桌面文件为快捷方式，不再重复询问。",
				"了解主要界面：底部 Dock 栏 + 应用面板、大面板、桌面小组件（时钟/天气/音乐/律动），具体用法见本页各小节。"
			}),
			("Dock 栏", new string[]
			{
				"启动应用：点击图标，重复点击同一图标可在其窗口之间切换；悬浮图标可预览窗口缩略图，点击缩略图切换。",
				"固定应用：把应用图标拖到 Dock 栏即可固定；也可右键图标菜单选择「固定到 Dock」，或在 Dock 右键 →「添加程序 / 文件 / 文件夹」。",
				"右键图标菜单：打开、文件所在位置、文件属性、系统右键菜单、修改图标等；可修改名称、图标、从 Dock 移除。",
				"在 Dock 上滚动滚轮：滚动切换桌面，向下滚动可查看全部打开的窗口列表。",
				"系统入口：菜单/电源、音量菜单、Wi-Fi / 蓝牙快速菜单、亮度滑块、桌面控制中心等，可在「Dock DIY」页各开关。",
				"运行列表：滚动显示所有运行中的程序，点击切换窗口。",
				"未固定 30 秒内：自动收纳到「最近」。",
				"自动隐藏：在「Dock DIY」页设置鼠标靠近屏幕边缘即弹出，也可直接右键 Dock 切换。"
			}),
			("应用面板", new string[]
			{
				"打开方式：默认快捷键 Ctrl+Alt+Space；托盘菜单「应用面板」；Dock 上的应用入口。",
				"搜索启动：直接输入名称搜索系统应用、文件与文件夹，回车或点击结果启动。",
				"图标操作：点「选择」选中后点击移除；拖拽图标可调顺序与位置，尺寸也可直接拖拽。",
				"导入内容：点「添加应用」按钮或快捷键 Ctrl+Alt+A，选择文件/文件夹直接上架面板；开启自动识别后，安装新应用/新建的快捷方式会自动加入面板（并可自动固定到 Dock 栏）。",
				"分组管理：将应用、文件夹和项目文件合成一组，一次点击同时拉起一套工具；托盘菜单也可直接打开已保存的分组。",
				"外观方案：深浅色/切换布局样式，适合不同桌面快速换装。",
				"点选定位：位置或尺寸乱了用「重置面板位置和尺寸」一键复位；关闭「点击外部自动收起」可常驻。"
			}),
			("控制中心", new string[]
			{
				"入口：Dock 上的控制中心图标，点击后在 Dock 上方展开；强调色突出当前状态。",
				"快捷模块：蓝牙、Wi-Fi、亮度、音量，编辑快捷模块支持拖拽排序。",
				"音量模块：音量合成器、音频设备切换（默认播放设备）；亮度模块：拖拽调节系统亮度；网络模块：无线显示（投屏）。",
				"音乐设备：切换默认播放设备，与系统设置同步；投屏支持搜索无线显示器，由系统设置管理。",
				"各模块开关与顺序在「自定义外观」页调整。"
			}),
			("壁纸", new string[]
			{
				"静态壁纸：在「壁纸」页选择本地图片作为桌面壁纸，支持一键恢复系统壁纸。",
				"视频动态壁纸：选择本地视频作为动态壁纸，基于 WebView2 内核渲染；未安装 WebView2 运行时时会弹窗提示，点「是」直接打开微软官方下载页。",
				"循环无缝：视频使用内核原生循环播放，循环接缝处不再有停顿或黑帧。",
				"自动暂停：进入全屏游戏（游戏模式）时停止解码降低占用；被其他窗口完全遮挡超过 30 秒会释放 WebView2 进程（内存+显存）；遮挡解除后自动重建并从暂停处继续播放。",
				"超分辨率代理：4K 及以上视频会在后台用 FFmpeg 转成屏幕分辨率的 H.264 代理文件（缓存于配置目录 VideoProxy），转码期间先播原片，代理就绪后无缝切换，明显降低 CPU/内存占用。",
				"注意：与 Wallpaper Engine 同时运行会互相抢占壁纸层，二选一使用。"
			}),
			("灵动岛", new string[]
			{
				"灵动岛：常驻顶部的胶囊窗口，展示音乐封面、播放进度、通知等动态内容；样式与显示内容在「灵动岛」页调整。",
				"歌词：三源并行获取（网易云、QQ 音乐、lrclib，优先取带逐行时间戳的歌词），本地同目录 .lrc 文件与音频内嵌歌词（USLT/SYLT/FLAC LYRICS）兜底；自动锚点对齐当前播放进度。",
				"歌词面板：播放时显示逐行歌词并可调样式，音乐暂停时自动静默。"
			}),
			("桌面组件", new string[]
			{
				"桌面时钟：时:分:秒 + 日期，右键组件菜单开启；支持整点报时、倒计时、自动夜间模式、字体与颜色。",
				"天气：组件设置中开启后即时生效，可自定义城市，数据本地缓存。",
				"音乐律动：跟随系统媒体会话（GSMTC）的音频频谱，6 种样式 + 10 种配色；音乐暂停或无声时律动自动静默。",
				"设备电量：可显示电脑 / 鼠标 / 键盘电量（鼠标键盘需设备支持，可选 BatteryHub 扩展轮询）。",
				"背景外观：组件背景跟随大面板的全局材质与透明度（在「自定义外观」页调整），不再有独立的组件材质选项。",
				"拖动组件调整位置；右键组件菜单可定位、设置、固定位置，重启后按已保存位置恢复。"
			}),
			("音乐控制", new string[]
			{
				"自动识别：支持网易云音乐、QQ 音乐、酷狗、汽水音乐等；当前播放与系统「媒体信息同步 / 系统媒体信息」联动，进度条实时跟随，并可调音量与播放状态。",
				"按钮控制：播放/暂停、上一首/下一首、进度拖动；依赖系统媒体信息，个别播放器不支持时以播放器内操作为准。",
				"音乐列表：托盘菜单 →「音乐列表」，列表持久保存，支持收藏与循环播放。",
				"识别不到时：先确认播放器已开启系统媒体信息同步；仍未开始时请先开始播放，有输出信号后即可控制。"
			}),
			("快捷键", new string[]
			{
				"默认组合（Ctrl+Alt）：Space 展开/收起面板；T 显示/隐藏桌面组件；E 显示/隐藏桌面图标；A 添加应用；S 打开设置；R 恢复全部桌面图标；H Windows 任务栏自动隐藏。占用时可在设置中改绑。",
				"修改：「快捷键与开关」页对应项的「录制」按钮，直接按下想要的组合键即可。",
				"每项前方显示注册状态：已注册 / 未注册（快捷键冲突时请换组合）/ 已关闭。",
				"改动实时生效；左下角「恢复默认快捷键」一键还原。",
				"全局热键：图标显隐等状态只在 GlassBoard 运行期间维持，退出后恢复系统默认状态。"
			}),
			("个性化外观", new string[]
			{
				"全局外观：在「自定义外观」页统一调整 Dock、大面板、小组件与桌面组件的材质（标准毛玻璃 / 轻盈通透 / 浓郁实色 / 深色哑光）、强调色 7 种（可选自定义 #RRGGBB）、透明度、圆角；桌面组件背景跟随全局材质与透明度。",
				"大面板：尺寸、行数（短行/中行/全行）、透明度、锁定位置、点击外部自动收起；内容方式图标、系统图标等。",
				"Dock DIY：一步切换预设（深色/浅色/跟随），图标尺寸 32–64px、间距、圆角、透明度、悬停放大、显示图标名称、菜单/系统/电源/Wi-Fi 开关/运行列表/桌面控制中心等系统入口开关、强调色 6 种、分隔线、锁定图标、设置状态入口。",
				"Dock 位置：左/下/右、悬停轻微收起、贴屏幕边缘距离；「锁定 Dock 位置」一键复位，右键 Dock →「解锁位置」临时解锁。",
				"所有设置即时预览，关闭设置窗口立即生效；改乱可点「恢复默认」按钮。"
			}),
			("通用与维护", new string[]
			{
				"开机自启：在「开机启动」页勾选；版本更新提示在「重要提示」页查看。",
				"自动识别新应用/桌面图标：安装新应用或新建的快捷方式自动加入面板。",
				"游戏模式：进入全屏游戏后自动隐藏 Dock、大面板、桌面组件并全静默（视频壁纸同步暂停解码），退出全屏自动恢复；可在设置中开启「检测到全屏应用时自动进入」，或右键托盘菜单手动开关；全屏判定带防抖，短暂全屏闪烁不会误触发。",
				"找回旧版布局：版本更新后布局未迁移可从设置恢复。",
				"备份与恢复：备份包含全部设置、桌面布局、快捷键、分组等；恢复时用备份覆盖当前配置（配置文件在备份压缩包内）。",
				"本地数据位置：%LocalAppData%\\GlassBoard（layout.json 等），删除该目录会恢复默认配置。",
				"设置窗口入口：Dock 齿轮图标、托盘菜单、快捷键 Ctrl+Alt+S。"
			}),
			("常见问题", new string[]
			{
				"音乐识别不到：播放器需开启系统媒体信息同步；个别网页/视频站音源会被忽略，源码构建请保证 lib\\NPSMLib.dll 与程序在同一目录。",
				"快捷键没反应：设置页查看注册状态，被占用时请换组合，点「重新注册当前快捷键」。",
				"Dock 不见了：检查是否误开游戏模式或自动隐藏；触发范围太小可调大；托盘菜单「恢复桌面」一键还原。",
				"壁纸或视频壁纸不显示：若提示未安装 WebView2 运行时，点弹窗「是」打开官方下载页安装后重启；与 Wallpaper Engine 同时运行会冲突（WPE 运行时 GlassBoard 壁纸自动让位），二选一。",
				"任务栏和图标乱：拖拽图标调整顺序，位置尺寸异常时用「重置面板位置和尺寸」。",
				"桌面组件失效：关闭组件再重新开启，或托盘菜单重启桌面组件。",
				"想彻底重置：删除 %LocalAppData%\\GlassBoard 目录（建议先导出备份，再重启程序）。"
			})
		};

		// 小节卡片渲染：标题行（箭头 + 标题，点击展开/收起）+ 正文（默认折叠）
		foreach ((string title, string[] lines) in data)
		{
			Border card = new Border
			{
				Background = cardBrush,
				BorderBrush = lineBrush,
				BorderThickness = new Thickness(1.0),
				CornerRadius = new CornerRadius(10.0),
				Padding = new Thickness(14.0, 12.0, 14.0, 12.0),
				Margin = new Thickness(0.0, 0.0, 0.0, 10.0)
			};
			StackPanel inner = new StackPanel();
			card.Child = inner;
			Grid head = new Grid();
			head.ColumnDefinitions.Add(new ColumnDefinition
			{
				Width = GridLength.Auto
			});
			head.ColumnDefinitions.Add(new ColumnDefinition());
			TextBlock arrow = new TextBlock
			{
				Text = "\u25B8",
				FontSize = 12.0,
				Foreground = accent,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(0.0, 0.0, 8.0, 7.0),
				Background = Brushes.Transparent,
				Cursor = Cursors.Hand
			};
			Grid.SetColumn(arrow, 0);
			head.Children.Add(arrow);
			TextBlock titleBlock = new TextBlock
			{
				FontSize = 15.5,
				FontWeight = FontWeights.SemiBold,
				Foreground = Brushes.White,
				TextWrapping = TextWrapping.Wrap,
				Background = Brushes.Transparent,
				Cursor = Cursors.Hand,
				Margin = new Thickness(0.0, 0.0, 0.0, 7.0)
			};
			Grid.SetColumn(titleBlock, 1);
			head.Children.Add(titleBlock);
			inner.Children.Add(head);
			TextBlock body = new TextBlock
			{
				FontSize = 12.5,
				Foreground = Brushes.LightGray,
				TextWrapping = TextWrapping.Wrap,
				LineHeight = 21.0,
				Visibility = Visibility.Collapsed
			};
			inner.Children.Add(body);
			Section sec = new Section
			{
				Title = title,
				Lines = lines,
				Card = card,
				TitleBlock = titleBlock,
				ArrowBlock = arrow,
				BodyBlock = body,
				Expanded = false
			};
			FillLines(titleBlock, new string[1] { title }, "");
			FillLines(body, lines, "");
			content.Children.Add(card);
			sections.Add(sec);

			void Toggle()
			{
				sec.Expanded = !sec.Expanded;
				sec.BodyBlock.Visibility = (sec.Expanded ? Visibility.Visible : Visibility.Collapsed);
				sec.ArrowBlock.Text = (sec.Expanded ? "\u25BE" : "\u25B8");
			}
			MouseButtonEventHandler toggleHandler = (object s, MouseButtonEventArgs e) =>
			{
				Toggle();
				e.Handled = true;
			};
			titleBlock.MouseLeftButtonUp += toggleHandler;
			arrow.MouseLeftButtonUp += toggleHandler;
		}

		// 搜索框 + 占位提示 + 结果统计
		Grid root = new Grid
		{
			Margin = new Thickness(10.0, 8.0, 0.0, 8.0)
		};
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
		root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12.0) });
		root.RowDefinitions.Add(new RowDefinition());
		Border searchShell = new Border
		{
			Background = cardBrush,
			BorderBrush = lineBrush,
			BorderThickness = new Thickness(1.0),
			CornerRadius = new CornerRadius(8.0)
		};
		Grid searchGrid = new Grid();
		searchShell.Child = searchGrid;
		TextBox searchBox = new TextBox
		{
			Background = Brushes.Transparent,
			BorderThickness = new Thickness(0.0),
			Foreground = Brushes.White,
			CaretBrush = Brushes.White,
			FontSize = 14.0,
			Padding = new Thickness(12.0, 9.0, 12.0, 9.0),
			MinHeight = 40.0,
			VerticalContentAlignment = VerticalAlignment.Center
		};
		searchGrid.Children.Add(searchBox);
		TextBlock hint = new TextBlock
		{
			Text = "搜索功能、设置、常见问题…",
			Foreground = Brushes.LightGray,
			FontSize = 14.0,
			Margin = new Thickness(14.0, 0.0, 0.0, 0.0),
			VerticalAlignment = VerticalAlignment.Center,
			IsHitTestVisible = false
		};
		searchGrid.Children.Add(hint);
		root.Children.Add(searchShell);
		TextBlock status = new TextBlock
		{
			FontSize = 11.5,
			Foreground = Brushes.LightGray,
			Margin = new Thickness(4.0, 7.0, 0.0, 0.0)
		};
		Grid.SetRow(status, 1);
		root.Children.Add(status);
		Grid.SetRow(scroll, 3);
		root.Children.Add(scroll);

		void ApplyFilter()
		{
			string q = searchBox.Text.Trim();
			hint.Visibility = (searchBox.Text.Length == 0) ? Visibility.Visible : Visibility.Collapsed;
			foreach (Section s in sections)
			{
				FillLines(s.TitleBlock, new string[1] { s.Title }, q);
				FillLines(s.BodyBlock, s.Lines, q);
			}
			if (q.Length == 0)
			{
				foreach (Section s in sections)
				{
					s.Card.Visibility = Visibility.Visible;
					// 无搜索词时保持各小节的展开/收起状态不变（用户手动切换的状态不被打扰）
				}
				noResult.Visibility = Visibility.Collapsed;
				status.Text = "共 " + sections.Count + " 个模块 · 输入关键词快速查找，点击小节标题展开详情";
				return;
			}
			int visible = 0;
			foreach (Section s in sections)
			{
				bool hit = s.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || s.Lines.Any((string l) => l.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
				s.Card.Visibility = (hit ? Visibility.Visible : Visibility.Collapsed);
				if (hit)
				{
					visible++;
					// 命中的小节自动展开正文（关键词高亮在 FillLines 内完成）
					s.Expanded = true;
					s.BodyBlock.Visibility = Visibility.Visible;
					s.ArrowBlock.Text = "\u25BE";
				}
			}
			noResult.Visibility = ((visible == 0) ? Visibility.Visible : Visibility.Collapsed);
			status.Text = ((visible == 0) ? ("没有找到与「" + q + "」相关的内容") : ("找到 " + visible + " 个相关小节"));
		}

		searchBox.TextChanged += (object s, TextChangedEventArgs e) =>
		{
			ApplyFilter();
		};
		ApplyFilter();
		TabItem item = new TabItem
		{
			Header = "使用说明",
			Content = root
		};
		tabs.Items.Add(item);
	}

	// 行级关键词高亮：命中片段用强调色背景标记，其余保持原样式
	private static void FillLines(TextBlock block, string[] lines, string query)
	{
		block.Inlines.Clear();
		for (int i = 0; i < lines.Length; i++)
		{
			if (i > 0)
			{
				block.Inlines.Add(new LineBreak());
			}
			string line = lines[i];
			if (string.IsNullOrEmpty(line))
			{
				continue;
			}
			if (string.IsNullOrEmpty(query))
			{
				block.Inlines.Add(new Run(line));
				continue;
			}
			int idx = 0;
			while (true)
			{
				int hit = line.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase);
				if (hit < 0)
				{
					block.Inlines.Add(new Run(line.Substring(idx)));
					break;
				}
				if (hit > idx)
				{
					block.Inlines.Add(new Run(line.Substring(idx, hit - idx)));
				}
				Run mark = new Run(line.Substring(hit, query.Length))
				{
					Background = Polish.Color("#416AA9"),
					Foreground = Brushes.White
				};
				block.Inlines.Add(mark);
				idx = hit + query.Length;
				if (idx >= line.Length)
				{
					break;
				}
			}
		}
	}
}
