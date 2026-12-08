# Muse Windows 客户端（自制 · 非官方）

> ⚠️ **免责声明**：这是个人自制项目，与 Meta 官方**无关**。Muse 官方 Windows 版已经宣布、但尚未发布；本项目只是爱好者先行做的一个替代实现，请勿当作官方软件下载或传播。

在 Windows 上复刻 Muse Mac 版的结构：**一个 `Muse.exe`，同时是聊天窗口和本机代理** —— 打开它就能和云端的 Muse 对话；配合 Tailscale + SSH，云端的 Muse 还能看到这台电脑的屏幕、操作鼠标键盘、启动应用，就像坐在电脑跟前一样。

## 它是什么

- **聊天壳**：C# WinForms + WebView2，窗口里加载 `https://muse.ai`，自带图标、无浏览器外壳，登录状态持久保存（WebView2 数据在 `%LOCALAPPDATA%\Muse\WebView2`，第一次打开时用你自己的 Muse 账号登录一次即可）。
- **内置本机代理**：与聊天壳同一个进程，监听 `127.0.0.1:8765`，带 token 鉴权。接口：`/ping`、`/screenshot`（桌面截图）、`/windows`（窗口列表）、`/move`、`/click`、`/type`（剪贴板 + Ctrl+V，支持中文）、`/key`（SendKeys）、`/launch`（启动应用）、`/focus`（聚焦窗口）。
- **单实例**、默认窗口 1200×800，可通过注册表 HKCU Run 设置为登录自启。

## 账号切换（v1.1.0 新增）

像手机端一样，可以在多个 Muse 账号之间一键切换，不用退出重登：

- 窗口顶部有一条细栏，左边的按钮显示当前账号（如「账号：账号1 ▾」），点开菜单可以**切换账号**、**添加账号…**、**重命名当前账号…**、**删除当前账号…**；细栏右端和菜单底部都标有当前版本号。
- 每个账号有自己独立的 WebView2 数据目录，各自保持登录：切换就是换数据目录，不用重新登录。
- 最早的登录数据（`%LOCALAPPDATA%\Muse\WebView2`）原地保留为「账号1」，升级后不会丢登录；新账号的数据放在 `%LOCALAPPDATA%\Muse\Profiles\<id>`，账号列表存在 `%LOCALAPPDATA%\Muse\accounts.json`。
- 添加账号后会切到一个全新的登录页，在里面登录另一个账号即可；删账号时会先切走再删数据目录（正在使用的数据目录删不掉），且只剩一个账号时不能删。

## 架构

```
你在电脑前
   │  在 Muse.exe 里聊天
   ▼
Muse（云端） ──Tailscale 组网──▶ SSH ──▶ 本机 Muse.exe 内置代理
                                              │
                                              ├─ 截屏（看屏幕）
                                              ├─ 鼠标 / 键盘注入
                                              └─ 启动应用 / 聚焦窗口
```

- **只聊天**：什么都不用配，有网就行，**不需要** Tailscale、不需要 SSH。
- **要操控电脑**才需要打通后半段链路。新电脑第一次使用要配置三样（都是一次性的）：
  1. Tailscale 装好并加入你的 tailnet（不然云端够不着这台内网机器）；
  2. 打开 Windows 的 OpenSSH 服务，并把调用方的公钥加进 `authorized_keys`；
  3. 把客户端拷过去，运行 `Muse.exe`。
- 每台电脑在 Tailscale 里是独立设备，多台可同时在线，互不冲突。

## ⚠️ 安全警告（重要）

- **这个代理能实际控制你的电脑**（看屏幕、点鼠标、敲键盘、开程序）。只在**你自己的电脑**上运行它。
- 代理的口令在 `agent-token.txt` 里（首次运行时自动生成），**绝对不要外传**、不要提交进任何仓库。
- 代理**只监听回环地址 127.0.0.1**，不开任何公网/局域网端口；外网想够到它，必须先穿过 Tailscale + SSH 两道门。即便如此，也请只在可信网络环境里使用。
- Windows 的 **UAC 安全桌面代理点不了**（系统硬限制），遇到管理员弹窗仍需本人点击。
- 本程序**没有数字签名**，首次运行时 Windows SmartScreen 可能提示"已保护你的电脑"，点"更多信息 → 仍要运行"即可（介意的话请自行从源码构建）。

## 构建

环境：Windows + **.NET SDK 9** + **WebView2 运行时**（Win11 一般自带）。

```powershell
cd src
dotnet publish -c Release
```

- 源码在 `src/`：`Program.cs`（入口 + 单实例 + 拉起代理）、`MainForm.cs`（WebView2 聊天窗）、`AgentServer.cs`（内置代理）、`Muse.csproj`、`muse.ico`。
- `Muse.csproj` 引用 `src/lib/` 下的 WebView2 托管程序集（`Microsoft.Web.WebView2.Core.dll`、`Microsoft.Web.WebView2.WinForms.dll`、`WebView2Loader.dll`）。这些 DLL 可从微软官方 NuGet 包 `Microsoft.Web.WebView2` 里取得，放进 `src/lib/` 即可；便携包里也带了同款 DLL 可直接取用。
- 已知小问题：`AgentServer.cs` 里代理的 token/日志目录目前写死为 `D:\桌面\MuseWinAgent`（为与旧版 PowerShell 代理共用同一份 token）。你的桌面不在这个路径时，请改 `AgentDir` 常量后再构建 —— 这正是欢迎 PR 改进的点之一（见下）。

## 便携包（portable/）

`portable/` 是编译好的便携版：整份拷走、双击 `Muse.exe` 即用，不用安装。首次打开时在客户端里登录一次你自己的 Muse 账号，之后会记住。只聊天的话拷过去就能用；要启用远程操控，再按上面的"架构"一节配置 Tailscale + SSH。

## 求优化清单（欢迎高手 PR）

- [ ] **代码签名 / 正规安装包**：消除 SmartScreen 未签名提示。
- [ ] **更稳健的聚焦与输入注入**：窗口焦点抢夺、迟聚焦时打字落空的问题还偶发；SendInput / UI Automation 方案值得探索。
- [ ] **tsnet 内置组网探索**：把组网嵌进客户端、省掉单独装 Tailscale（官方嵌入库是 Go 的，与本 C# 工程如何结合是开放问题）。
- [ ] **token 目录去硬编码**：改成相对程序目录或 %LOCALAPPDATA% 下的固定位置。
- [ ] **UI 打磨**：托盘驻留、最小化到托盘、开机自启开关做进设置里。
- [ ] **多机管理**：多台被控电脑的清单与一键切换。

## 仓库结构

```
├─ README.md          本文件
├─ LICENSE            MIT
├─ src/               源码（C# / .NET 9 WinForms + WebView2）
│  ├─ Program.cs
│  ├─ MainForm.cs
│  ├─ AgentServer.cs
│  ├─ Muse.csproj
│  └─ muse.ico
└─ portable/          编译好的便携版（Muse.exe + WebView2 程序集 + muse.ico）
```

## 版本记录

- **v1.4.1**：对齐效果图：隐藏网页自带左侧图标栏、入口全部搬进侧边栏（顶部：新建对话/搜索对话/外观主题/账号，下面是「功能」分组）；历史对话读出网页里的真实标题、点击即可切换；输入框改成大悬浮圆角卡片，发送键与用户气泡改紫色；顶部大标志居中、行高加大；新增 PerMonitorV2 高清适配，文字按系统缩放原生渲染不再发糊。
- **v1.4.0**：WorkBuddy 风格操作界面：侧边栏改为悬浮圆角卡片（浅灰底 + 柔和阴影 + Muse 标志），标题栏融入背景；侧边栏新增「新建对话」（真开一个新旁聊）和「搜索」（打开并聚焦网页的搜索框）；浅色主题下网页背景与外壳融合、网页输入框悬浮卡片化。
- **v1.3.1**：侧边栏缩窄（216→152）+ 深色主题注入网页样式，中间网页内容一起变黑（切回浅色自动恢复）。
- **v1.3.0**：方案D侧边栏布局（账号置底）+ A/B/C 三套界面主题可切换（外观按钮）。
- **v1.2.0**：顶栏账号区视觉重做（自绘标题栏 + 悬浮菜单）。
- **v1.1.1**：口令与日志改存客户端目录、桌面文件夹合并（agent-token.txt / agent.log 改存 Muse.exe 所在目录，首次运行自动从旧 MuseWinAgent 目录迁移老口令；旧版备份与老 PowerShell 代理收进客户端目录下的 backup-v100 / legacy-powershell-agent 子文件夹）。
- **v1.1.0**：新增账号切换（多账号多数据目录）+ 版本号显示（细栏右端、菜单底部、exe 文件属性）。
- **v1.0.0**：首发（聊天壳 + 内置本机代理 + 便携包）。

## 许可证

MIT，见 [LICENSE](LICENSE)。
