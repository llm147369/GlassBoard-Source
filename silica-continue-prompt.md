继续开发 Silica（Rust 重写的 Windows 桌面启动台）。

## 项目与现状

- 源码目录：`D:\Users\32342\Desktop\代码\Silica`（5 个 crate 的 Cargo workspace，版本 0.1.0）
- 产品名 Silica，exe 名 Silica.exe，配置目录 `%LOCALAPPDATA%\Silica\`
- 当前状态：脚手架已完成，`Silica.exe` 可以成功运行（交换链崩溃已修复）。接下来先自测验收，再进入功能期。
- 行为规格来源：原项目 GlassBoard（C# 版）在本机 `D:\软件\GlassBoard-Source\src\GlassBoard\`，需要对齐行为时直接读对应源码，代码注释里标"行为对齐原项目 GlassBoard"。

## 技术栈（锁定，不许换）

纯 Rust stable，windows-rs；渲染 D3D11 + DXGI Flip-Model + DirectComposition + D2D 1.1 + DirectWrite；裸 Win32 分层无边框窗口（WS_EX_LAYERED/NOACTIVATE/TOOLWINDOW，不用 NOREDIRECTIONBITMAP）；per-monitor v2 DPI；托盘 Shell_NotifyIcon；配置 serde；日志 tracing。Win11 用 DWM 系统材质，Win10 用 DComp 高斯回退，运行时 RtlGetVersion 检测，不得编译期分叉。不迁壁纸层（WorkerW/Progman 桌面挂载、桌面捕获一律不写），不依赖 WebView2/.NET。

## 阶段一（现在做）：自测验收 1-6，全过再进功能期

用 `cargo +stable-x86_64-pc-windows-gnu build --release`（或你本机工具链）编译，逐条自测：
1. 毛玻璃无边框窗口出现，不抢焦点、不在任务栏/ALT-TAB
2. D2D 渲染 8 个图标占位，渲染走 vsync 不忙轮询
3. 悬停放大 1.4 倍 + 平滑回弹（这是核心手感，必须逐帧验证：指数平滑 k=1-exp(-dt/0.030)、smoothstep 距离衰减、限速、Z 置顶）
4. 托盘右键"退出"干净退出，无资源泄漏
5. 125%/150% DPI 文字图标不糊
6. 单 exe ≤10MB，启动到首帧 <300ms

每条记录验证方式与结果。有任何一条不过，先修好再继续。

## 阶段二：功能期第 1 项——配置体系

- silica-core 里实现配置加载：serde JSON，路径 `%LOCALAPPDATA%\Silica\config.json`（或你已定的布局名），启动时读，运行时改动立即落盘
- 字段起步：Dock 位置/屏幕、图标大小、缩放倍率、悬停权重曲线参数、透明度、开机自启
- Dock 当前硬编码的参数全部改为读配置，缺省值 = 现值（行为不变）
- 提供一个临时调试手段：改配置热生效（文件监听或托盘菜单"重新加载配置"）

## 阶段三：功能期第 2 项——真实图标引擎

- 扫描开始菜单与桌面快捷方式（.lnk 解析）、按名称去重、拼音首字母过滤（中文支持）
- 图标解出：ICO/PNG/EXE 内嵌图标，大小 32/64 两档缓存到 `%LOCALAPPDATA%\Silica\icons\`
- Dock 的 8 个占位换成真实应用图标；图标加载失败时显示纯色圆角占位（行为对齐原项目图标管线）

## 规则

- 每次只跑一次程序验证，失败就看 `%LOCALAPPDATA%\Silica\session.log` 修，不要在崩溃程序上反复运行
- 注释中文；句柄/COM 正确 Drop；不抄 C# 类名，按 Rust 习惯重构
- 每完成一个阶段，输出改动文件清单 + 自测结果，等下一步指令
