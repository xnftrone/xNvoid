<div align="center">

# xNvoid

**Windows 全维录屏应用隐身工作台 · Full-Surface Application Stealth Studio for Screen Recording**

[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20(2004%2B)%20%7C%20Windows%2011-2563EB?style=flat-square)](#环境与构建)
[![Arch](https://img.shields.io/badge/Target%20Apps-x64%20%26%20x86%20(WOW64)-059669?style=flat-square)](#核心架构)
[![Runtime](https://img.shields.io/badge/Package-Single--File%20Portable%20EXE-7C3AED?style=flat-square)](#快速使用)

在 **OBS 全屏采集、腾讯会议 / 飞书 / Zoom / Teams 桌面共享、系统截图录屏** 中让指定应用**彻底人间蒸发且看不出任何端倪**——主窗口、DWM 阴影、右键弹窗、底部任务栏、Alt+Tab、分屏贴靠助手、右下角托盘气泡乃至提示音一并抹除，而在你自己的物理显示器上保持 100% 正常可见与丝滑交互。

</div>

---

## 为什么做 xNvoid？

市面上常见的基于 `SetWindowDisplayAffinity` 的小工具（如 `Invisiwind`、`WinHider`、`HideMyWindows`）在实际录屏中往往存在大量「一眼露馅」的死角（详见 [前期调研与技术架构 RESEARCH.md](RESEARCH.md)）：

- **右键菜单 / 下拉框 / Tooltip 闪现漏帧**：外部定时轮询导致新建瞬态弹窗在录像前几帧直接暴露；
- **底部任务栏与右下角托盘残留**：画面虽然没了，但底部任务栏还亮着焦点指示条，右下角状态栏托盘还在闪烁或弹气泡通知；
- **鼠标与焦点露馅**：看参考资料时点击隐藏窗口导致底层录制软件标题栏失焦变灰，或鼠标移过空白壁纸突变成 `I` 型输入光标；
- **软件重启失效 & 崩溃留孤儿窗口**：目标应用关掉重开后首帧泄漏；或者管理器异常退出后，被隐藏任务栏且最小化的目标窗口永久无法找回。

**xNvoid** 从底层内核交互与多色彩分区工作台两个维度彻底解决了上述全部痛点。

---

## 八维无痕能力矩阵

| 暴露维度 | xNvoid 处理机制 | 实际录屏表现 |
| :--- | :--- | :--- |
| **1. 主窗口与 DWM 阴影** | 双架构（`x64` + `x86` WOW64）原生引擎驻留进程内设置 `WDA_EXCLUDEFROMCAPTURE` (`0x11`) | 窗口本体、圆角边框与四周 DWM 投影阴影 **0 像素残留**，直接透出底层画面 |
| **2. 右键菜单 / 下拉框 / Tooltip** | 进程内挂载 **`WINEVENT_INCONTEXT` 线程同步钩子** | 在 `CreateWindowEx` / `ShowWindow` 送显第 0 帧前同步排除，**严格零帧泄漏** |
| **3. 底部系统任务栏** | 进程内 COM `ITaskbarList::DeleteTab` 无闪烁抽离按钮 | 无窗口闪烁、不丢焦点，任务栏图标与底部亮条彻底消失，相邻图标自然合拢 |
| **4. Alt+Tab / Win+Tab / 贴靠助手** | 智能快照并切换 `GWL_EXSTYLE` 扩展工具窗属性 | 录屏中切换窗口或拖拽分屏触发 **Win11 贴靠助手** 时不出现该应用卡片 |
| **5. 右下角系统托盘与通知气泡** | Win11 `NotifyIconSettings` 即时收起 + 进程内 PE IAT 挂钩 `Shell_NotifyIconA/W` | 免重启资源管理器瞬间收起右下角托盘图标，并自动剥离 `NIF_INFO` 弹窗气泡 |
| **6. 光标变形与焦点抢夺** | **幽灵悬浮提词器 + 鼠标点击穿透 (`WS_EX_TRANSPARENT`)** | 资料半透明置顶浮于屏幕供自己阅读，鼠标点击 100% 直达底层被录软件 |
| **7. 消息提示音入麦** | CoreAudio WASAPI `IAudioSessionManager2` 进程级静音 | 可选一键屏蔽该软件音频会话，防止后台聊天提示音混入 OBS 桌面音轨 |
| **8. 开关重启与伴生子进程** | 桌面级 `WinEventHook` 毫秒级监听 + 安全同目录子进程联动 + 离线 `.exe` 预布防 | 软件随时关闭再开自动恢复隐身；主程序拉起独立小程序/预览窗自动联动隐藏 |

---

## 核心架构与进程崩溃自愈

```mermaid
flowchart TB
    subgraph Studio["dist/xNvoid.exe (单文件便携工作台)"]
        UI["Bento 多色彩分区自隐身 GUI\n(自身窗口 + 内部菜单/文件框全排除)"]
        Ctrl["StealthController 核心守护\nOut-of-Context WinEventHook + 规则持久化"]
        Tray["TrayStealthService\nWin11 NotifyIconSettings + 自愈日志"]
        Audio["AudioMuteService\nWASAPI 进程级会话静音"]
        Mirror["ScreenMirrorService\nBgr32 DWM 实况录屏监视器 (无黄框)"]
    end

    UI --> Ctrl
    Ctrl --> Tray
    Ctrl --> Audio
    UI --> Mirror

    Ctrl -- "预置原子控制块 + HWND_MESSAGE 微秒信令" --> Agent64["xNvoid.Agent.x64.dll\n(64位目标进程内无锁化驻留层)"]
    Ctrl -- "WOW64 桥接器 Helper.x86.exe" --> Agent86["xNvoid.Agent.x86.dll\n(32位目标进程内无锁化驻留层)"]

    Agent64 -. "MsgWait 监听控制器内核 SYNCHRONIZE 句柄\n(<1ms 强杀断连自动还原窗口并 FreeLibrary 自卸载)" .-> Ctrl
    Agent86 -. "MsgWait 监听控制器内核 SYNCHRONIZE 句柄\n(<1ms 强杀断连自动还原窗口并 FreeLibrary 自卸载)" .-> Ctrl
```

### 工程级稳定性保障
- **严格单文件免安装**：`xNvoid.Agent.x64.dll`、`xNvoid.Agent.x86.dll`、`xNvoid.Helper.x86.exe` 及 WPF 原生渲染库全部内嵌于唯一单文件 `dist\xNvoid.exe` 中，运行时按 SHA-256 内容寻址解包至 `%LOCALAPPDATA%\xNvoid\runtime\<hash>\`，升级绝不锁文件。
- **零 Shellcode & 无死锁锁序纪律**：不分配任何 `PAGE_EXECUTE_READWRITE` 可执行远程内存；进程内 `SRWLOCK` 仅保护纯内存哈希读写（`<2μs`），绝不跨 `SetWindowLongPtr` / `SetWindowPos` / COM 调用持锁，从根源消除 UI 线程重入死锁。
- **外科手术级系统宿主隔离**：对 `explorer.exe` 仅精确作用于 `CabinetWClass` 文件夹窗口（绝不误伤桌面壁纸与系统任务栏）；对 `ApplicationFrameHost.exe` 自动解析子 `CoreWindow` 真实 UWP 进程并按单句柄精准隐身。
- **强杀崩溃 `<1ms` 自愈**：退出 `xNvoid` 自动无损还原所有窗口与托盘；即便 `xNvoid.exe` 被 `taskkill /F` 强制杀死，所有目标进程内的 Agent 也会瞬间捕获内核进程句柄信号，自动恢复 `WDA_NONE`、还原扩展样式、归还任务栏按钮并从目标内存彻底自卸载。

---

## 快速使用

1. 运行单文件 `dist\xNvoid.exe`。
2. **第 1 步（翡翠绿区 · 彻底抹除）**：在左侧列表中打开目标软件的开关，卡片变为翡翠绿护盾态并展示当前激活的抹除层标签。
3. **第 2 步（紫罗兰区 · 提词穿透）**：若需边录屏边看讲稿/AI/笔记，点卡片「精控 ▾」开启 **幽灵悬浮提词器 + 鼠标点击穿透**，按需拖动本机可见不透明度滑块。
4. **第 3 步（右侧深色演播室监视器 · 实况核验）**：观察右侧深色实况画面——右侧直连系统 DWM 录屏合成层（且不会触发 Win11 黄色采集边框），只要右侧画面里看不见，OBS 与会议共享就 100% 录不到。

### 全局热键

| 快捷键 | 功能说明 |
| :--- | :--- |
| `Alt + V`（冲突时自动回退 `Ctrl + Alt + V`） | 随时呼出 / 隐藏 `xNvoid` 工作台（即使开启了自身「藏任务栏 + 藏托盘」，也可按此键或再次双击 `xNvoid.exe` 唤回） |
| `Alt + Shift + H` | 一键将**当前前台活动窗口**所属软件加入隐身 / 恢复可见 |
| `Alt + Shift + G` | 全局一键切换所有已隐身软件的 **幽灵鼠标点击穿透** 状态 |
| `Alt + Shift + R` | 紧急暂停 / 恢复全局隐身总开关 |

---

## 环境与构建

### 编译依赖
- Windows 10 (Build 19041 / 2004+) 或 Windows 11 x64
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Visual Studio 2019 / 2022 C++ Build Tools（包含 MSVC `x64` + `x86` 编译器与 Windows 10/11 SDK）

### 一键编译单文件发布包
```bat
build.cmd
```
构建产物位于 `dist\xNvoid.exe`。

### 运行 9 项端到端自动化实测
```bat
tests\run-tests.cmd
```
自动化测试会编译真实的 64 位与 32 位外部 Win32 目标进程，逐像素验证：x64 隐身与 DWM 阴影 0 像素泄漏、动态弹窗 0 帧同步拦截、幽灵穿透属性切换、目标进程强杀重启自动重隐身、x86 WOW64 32 位进程隐身、Bento GUI 自隐身与 `Bgr32` 实况监视器非空像素校验、优雅退出还原，以及强杀 `dist\xNvoid.exe` 后的内核句柄断连自愈卸载。

---

## 目录结构

```text
xNvoid/
├── native/
│   ├── Agent.cpp           # x64 & x86 同源进程内无锁化零帧隐身与托盘拦截引擎
│   ├── Helper32.cpp        # 32 位 WOW64 进程零 Shellcode 远程加载桥接器
│   ├── Icon.ps1            # 多分辨率矢量图标生成脚本
│   └── build-native.cmd    # 双架构原生组件编译脚本
├── src/
│   ├── Core/
│   │   ├── StealthController.cs    # 核心事件驱动控制器、IPC 信令与持久化管理
│   │   ├── TrayStealthService.cs   # Win11 NotifyIconSettings 托盘控制与崩溃日志恢复
│   │   ├── AudioMuteService.cs     # CoreAudio WASAPI 进程级防漏音服务
│   │   ├── ScreenMirrorService.cs  # DWM Bgr32 实时录屏视角采集服务
│   │   ├── SelfTrayIcon.cs         # 纯 Win32 自身托盘封装
│   │   ├── RuntimeExtractor.cs     # 单文件内嵌双架构引擎哈希解包器
│   │   ├── Models.cs               # 规则与运行态快照模型
│   │   └── NativeMethods.cs        # Win32 / DWM / Shell / GDI 互操作声明
│   ├── Theme/
│   │   └── StudioBentoTheme.xaml   # Bento 多色彩层级视觉主题与自定义控件模板
│   ├── MainWindow.xaml(.cs)        # 主工作台界面、卡片增量同步与热键调度
│   └── App.xaml(.cs)               # 单实例唤醒锁与安全退出控制
├── tests/
│   ├── TargetApp.cpp       # 真实外部 x64/x86 Win32 测试靶机（含托盘与动态弹窗）
│   ├── Program.cs          # 9 阶段像素级端到端自动化验证套件
│   └── run-tests.cmd       # 一键测试入口
├── build.cmd               # 一键单文件发布构建脚本
├── RESEARCH.md             # 竞品缺陷调研与底层技术原理文档
└── README.md
```
