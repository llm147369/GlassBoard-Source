````text
你是 Windows 桌面应用工程师。我要把一个 C# / WPF 桌面项目重写为纯 Rust 原生实现，本轮只搭框架，不追求功能对等。原项目源码就在本地：D:\软件\GlassBoard-Source（你可以直接读取该目录下的源文件作为"行为规格"参考；如果读不到，告诉我，我逐个发给你）。不要翻译原代码，允许重新设计内部结构。

## 项目是什么

原项目 GlassBoard（Windows 桌面启动台），重写版定名 **Silica**（二氧化硅，玻璃的成分）。包含：
- Dock 栏（悬停放大、倒影、启动/激活应用、托盘区）
- 应用启动台（搜索、网格、拼音首字母过滤）
- 灵动岛（展开/收起、通知、歌词、媒体控制）
- 桌面组件（时钟/天气/音乐/日历/监控/律动，可拖动、毛玻璃卡片）
- 系统托盘 + 设置窗口
- 在线更新器

## 重写边界（重要）

1. **不迁壁纸层**：静态壁纸、视频壁纸（WebView2）整体删除，涉及 WorkerW/Progman 桌面挂载、桌面捕获的代码一律不写。
2. **Windows 10 1809+ 和 Windows 11 都要支持**（x64）。玻璃材质抽象成两层：Win11 走系统材质（DWM_SYSTEMBACKDROP_TYPE，Mica/Acrylic，SetWindowCompositionAttribute）；Win10 回退 DirectComposition + 高斯模糊自烘焙（窗口后方 blur 后置层），不要用未公开 API。
3. 不依赖 WebView2、不依赖任何 .NET 组件。发布物为单个（或极少数）exe，无运行时依赖。

## 技术栈（锁定，不许换）

- 纯 Rust（stable），windows-rs 做所有 Win32/COM 调用
- 渲染：Direct3D 11 + DXGI（Flip-Model 交换链）+ DirectComposition + Direct2D 1.1 + DirectWrite
- 窗口：裸 Win32 分层无边框窗口（WS_EX_LAYERED / WS_EX_NOACTIVATE / WS_EX_TOOLWINDOW），per-monitor v2 DPI 感知
- 托盘：Shell_NotifyIcon；低层鼠标钩子可选
- 音频律动：WASAPI loopback（windows-rs 手写）+ rustfft
- 音乐会话：GSMTC（GlobalSystemMediaTransportControlsSessionManager）
- 配置：serde JSON；日志：tracing；更新器：reqwest
- UI 全部 D2D/DWrite 自绘（含圆角、阴影、文本），无第三方 GUI 框架

## 命名与版本（已定）

- 项目/产品名：**Silica**；exe：`Silica.exe`；托盘提示："Silica"
- Cargo workspace 模块：`silica-core`（配置/日志/窗口基类）、`silica-render`（D3D11/DComp/D2D 封装）、`silica-shell`（主程序：Dock 占位 + 托盘）、预留 `silica-audio`、`silica-updater`
- 配置/数据目录：`%LOCALAPPDATA%\Silica\`；日志文件 `session.log` / `error.log`
- **版本从 0.1.0 从头起步**，与原项目 GlassBoard 的版本号（v0.9.x）完全无关，不延续
- 行为对齐标注统一写"行为对齐原项目 GlassBoard"（不带版本号）

## 第一阶段交付（脚手架，本轮验收标准）

验收标准（全部满足才算完成）：
1. `cargo run --release` 弹出**一个毛玻璃无边框窗口**（Win11 系统材质，Win10 DComp 高斯回退），窗口不能抢焦点、不能出现在任务栏、ALT-TAB 里不可见。
2. 窗口上用 D2D 渲染**一排 8 个圆角方块图标占位**（纯色即可），渲染循环走 **vsync（Flip-Model present 等待垂直同步）**，不做忙轮询。
3. 鼠标悬停图标**放大 1.4 倍并平滑回弹**（参考原项目 DockWindow.cs 的帧驱动插值：每帧向目标值做指数平滑，不同图标按鼠标距离衰减权重，图标最大层级置顶）。这个是本项目渲染引擎的核心手感，必须复现。
4. 托盘图标出现，右键菜单含"退出"且能干净退出（销毁 DComp 设备、释放所有资源）。
5. DPI 感知正常：125%/150% 缩放下图标和文字不糊（DWrite 按 DPI 重建 text layout）。
6. release 构建单 exe ≤ 10MB，启动到首帧 < 300ms。
7. 附 README：依赖清单、构建命令、Win10/Win11 两套玻璃材质的运行时选择逻辑说明。

## 原文件清单（按需索取，只做行为规格）

- `DockWindow.cs` —— 悬停放大帧引擎、渲染帧驱动、图标管线（重点，手感要对）
- `GlassWindow.cs` / `GlassMaterials.cs` —— 玻璃基类与模糊烘焙（理解材质抽象要覆盖什么）
- `Controller.cs` —— 全局编排、托盘、设置页（了解系统边界）
- `IslandWindow.cs` —— 灵动岛状态机（本轮不实现，了解接口形态即可）
- `WidgetWindow.cs` —— 组件窗口（本轮不实现）
- `IslandAudio.cs` / `MusicEngine.cs` —— WASAPI 采集与 GSMTC（本轮不实现）
- `RunningWindows.cs` —— 窗口枚举/激活语义（启动台依赖，本轮了解）

## 规则

- 代码注释用中文；所有 Win32 句柄/COM 接口正确实现 Drop/Release，无泄漏
- 不抄原项目的类名和方法签名，按 Rust 习惯重构
- 遇到 Win10 专属 API 必须运行时检测（RtlGetVersion），不得用编译期开关把两个系统拆成两套二进制
- 每完成一个验收点，说明验证方式；不确定的行为（如悬停权重曲线）先照原项目算法实现，并在注释里标"行为对齐原项目 GlassBoard"
````