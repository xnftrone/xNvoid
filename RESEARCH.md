# xNvoid 2.0 · Windows 全维录屏隐身前期调研与架构方案

## 1. 现有同类开源与商业产品横向调研

在确立 `xNvoid 2.0` 架构前，我们对现有主流开源与桌面隐私工具进行了完整技术剖析，归纳了现有产品的核心机制与常见缺陷：

| 产品 / 开源项目 | 技术路线 | 核心短板与常见 Bug |
| --- | --- | --- |
| **Invisiwind** (`radiantly/Invisiwind`) | C++ DLL 注入调用 `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`，可选 `WS_EX_TOOLWINDOW` | 1. 仅按单次快照扫描窗口，应用内弹出**右键菜单、下拉框、Tooltip、新对话框**时会产生明显的数帧画面泄漏；<br>2. 缺少右下角**系统托盘图标与气泡通知**抹除；<br>3. 管理器异常退出后，若目标窗口处于最小化且已隐藏任务栏，会导致**目标窗口永久丢失无法唤回**。 |
| **WinHider** | Rust/C++ CLI + GUI，通过 `SetWindowLongPtr` 修改扩展样式并注入设置显示亲和性 | 1. 直接触发 `ShowWindow` / `SWP_FRAMECHANGED` 隐藏任务栏会导致目标窗口明显闪烁并丢失焦点；<br>2. 对多进程子程序（如 `WeChat.exe` 拉起 `WeChatAppEx.exe` 小程序/文章窗）缺乏目录级自动继承保护；<br>3. 无进程崩溃自动卸载与自愈恢复。 |
| **HideMyWindows / Hidely / Screen-Shield** | 定时轮询窗口句柄并执行注入或任务栏整体隐藏 | 1. 轮询周期（500ms~2s）导致应用**关闭重启后首帧/前几十帧直接暴露**在录屏画面中；<br>2. 部分工具粗暴隐藏整个系统任务栏，观众一眼即可看出桌面异常；<br>3. 不处理 **桌面音频提示音漏音** 与 **鼠标悬停空白处光标变形露馅** 问题。 |

---

## 2. Windows 11 录屏暴露面全量拆解（「看不出端倪」的 8 个维度）

要在全屏录制（OBS 显示器采集、腾讯会议/飞书/Zoom 桌面共享、Win11 截图录屏工具等）中让一个正在运行并使用的应用**彻底消失且毫无违和感**，必须同时封堵以下 8 个暴露面：

1. **主窗口及 DWM 阴影/圆角边框**：
   - Windows 10 (2004+) 与 Windows 11 的 DWM 合成器原生支持 `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)` (`0x11`)，但微软内核规定该 API **只能由窗口所属进程自身调用**。
   - 经在 Windows 11 Build 26200 上实测像素审计：开启 `0x11` 后，DWM 在采集合成通道中不仅剔除窗口客户区，连窗口四周的 **DWM 投影阴影（Drop Shadow）与圆角描边也实现了 0 像素残留**，直接透出底层壁纸或后方窗口。
2. **右键菜单 (`#32768`)、Tooltip (`tooltips_class32`)、下拉框与文件对话框（0 帧防漏）**：
   - 这些瞬态元素在 Win32/Chromium/Electron/WPF 中都是独立的顶层 `WS_POPUP` `HWND`！外部轮询必然漏帧。
   - **解决方案**：在注入目标进程内的原生引擎中挂载 **`WINEVENT_INCONTEXT` 同步上下文钩子**（`EVENT_OBJECT_CREATE` / `EVENT_OBJECT_SHOW`）。回调直接在目标 UI 线程的 `CreateWindowEx` / `ShowWindow` 返回前同步完成 `WDA_EXCLUDEFROMCAPTURE` 标记，实现严格 **0 帧无闪烁拦截**。
3. **底部系统任务栏图标与焦点高亮条**：
   - 若仅排除画面采集，任务栏上仍会留着该应用的图标（甚至在操作该应用时亮起底部焦点指示条）。
   - **解决方案**：在目标进程内通过 COM `ITaskbarList::DeleteTab(hwnd)` **零闪烁移除任务栏按钮**（剩余图标自然平滑合拢，无需 `SW_HIDE` 闪烁窗口），并在取消隐身或退出时调用 `AddTab(hwnd)` 原样归还。
4. **Alt+Tab、Win+Tab 任务视图与 Win11 贴靠助手（Snap Assist）**：
   - 录屏时拖拽其他正常窗口靠边分屏，Windows 11 会自动弹出「贴靠助手」展示所有后台窗口卡片。
   - **解决方案**：对非瞬态主窗口智能保存原始 `GWL_EXSTYLE`，剥离 `WS_EX_APPWINDOW` 并附加 `WS_EX_TOOLWINDOW`（不强制触发 `SWP_FRAMECHANGED`，避免破坏窗口客户区尺寸），使目标彻底从 Alt+Tab、Win+Tab 及贴靠助手名单中隐去。
5. **右下角系统托盘图标（「底部状态栏」）与右下角气泡弹窗 (`NIF_INFO`)**：
   - Windows 11 重构了 XAML 任务栏，传统 `ToolbarWindow32` `TB_HIDEBUTTON` 已彻底失效。
   - **双层解决方案**：
     - **存量托盘即时收起**：解析 `HKCU\Control Panel\NotifyIconSettings`（自动还原 `{6D809377-...}` 等 KnownFolder GUID 路径），将目标应用的 `IsPromoted` 设为 `0` 并写入崩溃自愈日志 `tray-journal.json`，无需重启 `explorer.exe` 即可瞬间从右下角状态栏抹除；
     - **增量托盘与气泡通知拦截**：进程内原生 Agent 对应用模块执行 PE IAT 挂钩（`Shell_NotifyIconW` / `Shell_NotifyIconA`），自动剥离 `NIF_INFO` 托盘气泡通知；对新注册托盘缓存完整 `NOTIFYICONDATAW` 并静默拦截，解除隐身时无损重放恢复（且绝不破坏存量托盘的 `uCallbackMessage` 点击回调）。
6. **子进程/伴生程序派生（如主程序拉起独立小程序/预览器进程）**：
   - **解决方案**：支持安全目录边界校验下的「同目录子程序联动保护」，并对 `explorer.exe`（仅精准作用于 `CabinetWClass` 文件夹窗口，绝不误伤桌面与系统任务栏）及 `ApplicationFrameHost.exe`（UWP `CoreWindow` 真实宿主解析，按单 `HWND` 精确隐身）做外科手术级分流。
7. **鼠标悬停空白处光标变形 / 抢夺底层窗口焦点露馅**：
   - 当隐藏窗口浮在桌面上，鼠标移过文字区变成 `I` 型输入光标，或点击隐藏窗口导致底层录制软件标题栏失焦变灰，都可能让细心的观众察觉端倪。
   - **解决方案**：独创 **「幽灵悬浮提词器 + 鼠标点击穿透 (`WS_EX_TRANSPARENT | WS_EX_LAYERED`)」** 模式（支持 `Alt+Shift+G` 全局一键切换与本机透明度无级调节），让参考笔记/AI 助手半透明浮在最顶层供自己阅读，而鼠标操作 100% 穿透到底层被录制软件，不抢焦点、不变光标。
8. **聊天/工具软件消息提示音录进桌面音轨**：
   - **解决方案**：集成 CoreAudio WASAPI `IAudioSessionManager2` 按进程 PID 会话静音开关（`MuteAudio`），一键阻断后台通知提示音进入 OBS 桌面音频。

---

## 3. 核心工程架构设计

```
                    ┌────────────────────────────────────────────────────────┐
                    │               dist\xNvoid.exe (单文件入口)              │
                    │  • 自隐身深色玻璃 WPF 控制台 (自身 + 内部下拉弹窗全排除) │
                    │  • Out-of-Context WinEventHook (毫秒级捕获应用开关重启)  │
                    │  • NotifyIconSettings 托盘引擎 + WASAPI 进程级静音服务   │
                    │  • DWM 实时录屏视角验证镜 (零黄框 BitBlt CAPTUREBLT)     │
                    └───────────────┬────────────────────────┬───────────────┘
          零 ACL 阻碍 HWND_MESSAGE  │                        │ 32位目标自动桥接
          + 原子控制块 + 内核句柄监护│                        ▼
            ┌───────────────────────┴──────┐      ┌──────────────────────────┐
            ▼                              ▼      │  xNvoid.Helper.x86.exe   │
┌───────────────────────────┐  ┌──────────────────┴────────┐                 │
│   xNvoid.Agent.x64.dll    │  │   xNvoid.Agent.x86.dll    │◄────────────────┘
│ (64位目标进程内原生驻留层) │  │ (32位 WOW64 进程内驻留层)  │
├───────────────────────────┤  ├───────────────────────────┤
│ • WINEVENT_INCONTEXT 0帧钩│  │ • 与 x64 同源编译全功能对等│
│ • ITaskbarList::DeleteTab │  │ • MsgWait 内核进程句柄监测 │
│ • Shell_NotifyIcon IAT 钩 │  │ • 管理器崩溃 <1ms 自动还原 │
│ • 幽灵穿透 & 退出自卸载   │  │   并 FreeLibrary 自卸载    │
└───────────────────────────┘  └───────────────────────────┘
```

### 关键稳定性保障（「不留孤儿窗口、不锁文件、不崩目标」）
- **零可执行 Shellcode 注入**：仅写入只读宽字符 DLL 路径并调用系统原生 `kernel32!LoadLibraryW`，不分配任何 `PAGE_EXECUTE_READWRITE` 内存页。
- **跨完整性无阻碍通信（Zero-ACL Friction IPC）**：采用预置原子状态块（`ipc\cmd-<pid>.bin`）配合 `HWND_MESSAGE` 注册窗口消息信令（`xNvoid.Agent.Sync.v2`）。目标 DLL 加载瞬间 0 往返延迟直接应用保护，且天然打通管理员（High IL）、普通进程（Medium IL）与受限沙盒环境，彻底规避命名管道跨完整性 ACL 拒绝问题。
- **内核级崩溃自愈（Kernel Process Handle Self-Healing）**：每个注入的 `Agent.dll` 在单线程 `MsgWaitForMultipleObjects` 中直接监听控制器的内核进程 `SYNCHRONIZE` 句柄（辅以跨完整性 `HWND_MESSAGE` 信标兜底）。一旦 `xNvoid.exe` 正常退出或被任务管理器 `taskkill /F` 强制杀死，Windows 内核在 `<1ms` 内触发句柄信号，所有目标进程内的 `Agent.dll` 立即自动执行 `WDA_NONE` 恢复、还原 `GWL_EXSTYLE`、调用 `ITaskbarList::AddTab` 找回任务栏图标、重放托盘图标，并调用 `FreeLibraryAndExitThread` 将自身彻底从目标进程内存卸载。
- **内容哈希运行时解包**：内嵌的 3 个原生组件按 SHA-256 摘要解包至 `%LOCALAPPDATA%\xNvoid\runtime\<hash>\`，升级版本绝不发生 DLL 文件占用冲突。
