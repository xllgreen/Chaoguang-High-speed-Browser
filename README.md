# 晁光高速浏览器 Chaoguang High Speed Browser

**中文** · [English](#english)

基于 WinUI 3 + 独立 CefSharp / CEF（Chromium Embedded Framework）内核的 Windows 桌面浏览器：本地优先、开源免费，内置广告/跟踪拦截、密码保险库、容器多账号、稍后读与本地知识库、鼠标手势/超级拖拽、局域网快传与 WebDAV 同步等功能。

- 代码仓库：[GitHub](https://github.com/xllgreen/Chaoguang-High-speed-Browser) · [Gitee](https://gitee.com/xll04/chaoguang-high-speed-browser) · [GitCode](https://gitcode.com/XLL111/Chaoguang-High-speed-Browser/releases)
- 隐私政策：<https://blog.medicalstu.cn/PrivacyPolicy.html>
- 使用条款：<https://blog.medicalstu.cn/TermsOfUse.html>
- 问题反馈 / 功能建议：[GitHub Issues](https://github.com/xllgreen/Chaoguang-High-speed-Browser/issues) · [Gitee Issues](https://gitee.com/xll04/chaoguang-high-speed-browser/issues)
- 更新日志：[CHANGELOG.md](CHANGELOG.md)

> v1.0.3 已在 GitHub / Gitee 正式发布；当前版本为 **v3.0.0（内部项目名称 lithium）**，保留上一版本全部功能并新增科技感首次进入动画、精简首屏与界面语言设置。应用内“检查更新”可在 GitHub / Gitee / GitCode 三个官方下载源之间切换，并与对应 Release 对齐。
>
> 内核说明：v1.0.3 起桌面版改用独立 CEF（Chromium Embedded Framework）内核，不再依赖 WebView2 Runtime。内置 CEF 扩展引擎支持 CRX 解包、`manifest.json` content_scripts 注入、`chrome-extension://` 资源服务与常用 `chrome.*` API，内置 NovaBay CRX 与 `.crx` 导入均可使用；同时支持 MV2（background.scripts / background.page、webRequest）与 MV3（service_worker、declarativeNetRequest）清单与后台上下文，页面增强也可使用「用户脚本与网址改写」（默认全局允许）。

---

## 功能特性

### 浏览与效率

- **多标签**：拖拽排序与分离、标签悬停预览、标签搜索、当前页静音、画中画；后台标签离开当前页面至少 5 分钟后才会自动休眠以释放内存，也可在主菜单手动“休眠全部后台标签”或“唤醒全部已休眠标签”，休眠标签带 💤 标识，恢复时有淡入动画。
- **地址栏与建议**：合并书签、历史、搜索记录，并提供百度联想词；左侧站点信息按钮区分安全连接 / 危险连接。
- **阅读与查找**：增强阅读模式（顶部阅读进度条、字号 / 行距 / 护眼·亮·暗主题、全文朗读 TTS）、页内悬浮查找条、整页或视口截图与标注、完全离线的本地 OCR（Windows.Media.Ocr），OCR 结果可一键复制文本、翻译 / 朗读或存为稍后读笔记。
- **页面增强**：网页字体大小、按站点记忆缩放、强制深色（始终或按时间段）、HTTPS 升级、安全 DNS（DoH，默认阿里 DNS）。
- **扩展（独立 CEF 扩展引擎）**：支持导入 `.crx` 扩展并随浏览器常驻；按 `manifest.json` 注入 `content_scripts` 与 CSS，提供 `chrome-extension://` 资源服务与常用 `chrome.*` API 兼容桥；工具栏图标左键显示内嵌 popup 浮层、右键可调整网站访问权限（仅单击时允许 / 仅当前网页 / 所有站点）、打开扩展选项、固定或删除；内置「万象星核 NovaBay」扩展。同时支持 MV2 与 MV3 的后台脚本/后台页面/Service Worker 与 `declarativeNetRequest` 规则。
- **新标签与历史**：内置快速拨号新标签页、完整历史页、收藏栏、搜索记录、主页按钮。
- **下载**：右侧滑出的下载侧边栏与完成通知；支持多线程分块加速（服务器支持 Range 时 8 路并行，否则自动回退单线程），可暂停 / 恢复 / 取消。

### 隐私与安全

- **广告 / 跟踪拦截**：内置域名与 URL 路径规则，默认开启，可在“设置 → 隐私与安全”开关；提供最近拦截记录与累计保护报告。它是浏览器自带的基础过滤，不是第三方扩展或订阅规则引擎。
- **隐私窗口**：独立窗口，标题栏、徽标与配色与普通窗口明显区分。
- **密码保险库**：AES-GCM + PBKDF2 加密；支持主密码与 Windows Hello；可导出 / 导入非明文的加密二进制 `.xll`，支持从 Edge / Chrome 的 CSV 导入；登录表单保存提示、保险库解锁后自动填充、强密码生成器。
- **浏览数据**：按时间范围清除历史、Cookie 与缓存；Cookie 策略可选“不阻止 / 仅阻止第三方 / 阻止所有”（“阻止所有”为每次导航后尽力清除）。
- **站点权限**：网站请求摄像头、麦克风、位置、通知等权限时先查本地规则（`permissions.json`），命中“允许 / 拒绝”则直接生效、不再弹窗；非安全（http 等）页面请求敏感权限默认拒绝；可通过主菜单“站点权限管理…”查看与修改已保存的授权。
- **错误报告**：未配置令牌时仅保存在本地 `error-reports/`；只有显式配置 GitHub / Gitee / GitCode 令牌后才会上传为对应平台的 Issue。

### 知识、同步与多账号

- **稍后读 + 本地全文知识库**：抽取正文保存，支持标题 / 正文 / 网址全文搜索与内置阅读器（`read-later.json`）。
- **容器标签**：多账号隔离，每个容器使用独立的 CEF RequestContext 与用户数据目录，并以彩色圆点标识；新建 / 编辑容器可自定义标识颜色，标签右键“移动到容器”可在不同账号环境间转移页面（固定标签会一并保留，隐私窗口中禁用此操作）。
- **无账号同步**：通过 WebDAV（坚果云等，使用“应用密码”而非登录密码）上传 / 下载配置包（偏好、书签、搜索历史）；上传时若检测到远端配置更新，会弹出三选一冲突对话框：保留本地并覆盖远端、以远端为准还原到本机（还原前自动把当前配置存入同步历史），或取消，避免静默覆盖。
- **局域网快传**：同一 Wi-Fi 下用手机浏览器或扫码访问本机临时站点，手机与电脑互传文件，无需账号或公网服务器。
- **鼠标手势 + 超级拖拽 + 标签悬停预览**：右键手势前进 / 后退 / 滚动，拖拽链接或搜索词在新标签打开；可在“更多”菜单查看说明与开关。
- **AI 侧边助手**：兼容 OpenAI 接口；首次启动可选择配置，可随时关闭或在设置中修改；未填写接口地址与密钥时不会启用，浏览器本身不内置任何密钥。面板内置“总结本页 / 翻译选中 / 解释代码”快捷动作，也可自由提问，用户提问与 AI 回复以独立气泡展示。

### 首次进入与语言

- v2.0.1 Annual 重写首次进入动画（全屏光效、旋转轨道、扫描光束与进度条，首屏仅保留品牌与一行标语），随后以 4 步极简向导完成语言（简体中文 / 繁體中文 / English / 日本語）、主页、搜索引擎、主题、启动方式与可选 AI 设置；语言选择持久化并同步到界面与 CEF 内核，也可在“设置 → 搜索与外观”中随时切换。

### 更新与配置

- 自动 / 手动检查更新，可在 GitHub、Gitee、GitCode 三个官方 Release 源之间切换；`.exe` / `.msi` 可直接安装，`.zip` 等下载后手动覆盖。
- 配置导入 / 导出为 JSON bundle（偏好、书签、搜索历史），WebDAV 下载的配置也复用同一套还原逻辑。

---

## 下载与安装

- 发布版为 **win-x64 自包含**包：已内置 .NET 8 与 Windows App Runtime，目标机器无需单独安装这两个运行时。
- **无需 WebView2 Runtime**：已内置独立 CEF（Chromium Embedded Framework）原生运行时（`libcef.dll`、`CefSharp.BrowserSubprocess.exe` 等），与系统 Edge / WebView2 完全隔离。
- **安装包（推荐）**：在 Release 资产中下载 `ChaoguangBrowser-Setup-3.0.0.exe`，双击按向导安装即可（由 Inno Setup 生成，支持选择安装目录、创建开始菜单快捷方式与卸载）。安装包目前**未做代码签名**，首次运行时 Windows SmartScreen 可能提示“Windows 已保护你的电脑”，点击“更多信息 → 仍要运行”即可继续；若安全软件拦截，请自行核验下载来源后放行。
- **免安装版**：也可下载 / 使用发布文件夹 `ChaoguangBrowser-win-x64/`，解压后直接运行其中的 `Chaoguang.Desktop.exe`，用户数据保存在本地（见下文“数据与隐私”），不写安装注册表、可整目录删除。

---

## 从源码构建

### 环境要求

- Windows 10（19041）或更高版本 / Windows 11，x64。
- Visual Studio 2026（含“.NET 桌面开发”与 Windows 应用 SDK / WinUI 相关组件），或安装 .NET 8 SDK + Windows App SDK。
- 无需 WebView2 Runtime：CEF 原生 Chromium 二进制随 NuGet 包 `CefSharp.WinForms.NETCore` 还原并随发布输出分发。

### Visual Studio

1. 打开 `Source Code/ChaoguangBrowser.sln`。
   - 注意：**不是** `Source Code/legacy-uwp/` 里的旧解决方案，那是早期 UWP 工程的归档，仅作参考。
2. 选择 `Debug` / `Release` 与平台 `win-x64`，将 `Chaoguang.Desktop` 设为启动项目运行。

### 命令行

在仓库根目录执行：

```powershell
# 调试构建
dotnet build "Source Code/Chaoguang.Desktop.csproj" -c Debug

# 自包含发布（使用内置发布配置文件）
dotnet publish "Source Code/Chaoguang.Desktop.csproj" -c Release `
  -p:PublishProfile=ChaoguangBrowser-win-x64
```

也可显式指定运行时与输出目录（安装脚本默认读取该发布目录）：

```powershell
dotnet publish "Source Code/Chaoguang.Desktop.csproj" -c Release `
  -r win-x64 --self-contained true `
  -o "Source Code/bin/Publish/ChaoguangBrowser-win-x64"
```

发布产物位于 `Source Code/bin/Publish/ChaoguangBrowser-win-x64/`，将整个文件夹压缩分发即可作为免安装版。

### 生成 Windows 安装包（Inno Setup）

1. 先按上面的 Release 自包含发布，确认产物位于 `Source Code/bin/Publish/ChaoguangBrowser-win-x64/`。
2. 安装 [Inno Setup](https://jrsoftware.org/isinfo.php)（6 或 7 版本均可）。
3. 编译安装脚本（在仓库根目录执行；ISCC 路径按实际安装版本调整）：

   ```powershell
   & "C:\Program Files\Inno Setup 7\ISCC.exe" "Source Code/installer/ChaoguangBrowser.iss"
   ```

   也可双击 `Source Code/installer/ChaoguangBrowser.iss` 用 Inno Setup Compiler 打开后编译；同目录的 `build-installer.bat` 末尾有 `pause`，适合在资源管理器中双击运行，不适合非交互自动化。
4. 成功后安装包输出到 `Source Code/bin/InstallerOutput/ChaoguangBrowser-Setup-<版本>.exe`（当前为 `ChaoguangBrowser-Setup-3.0.0.exe`）。版本号、`AppId`、发布者与默认安装目录等均在 `ChaoguangBrowser.iss` 中配置；**`AppId` 是 Windows 识别同一产品升级的固定标识，正式发布后不要随意更改**。

### 工程约定

- 工程设置了 `EnableDefaultItems=false`：**新增 `.cs` / `.xaml` 文件必须在 `Chaoguang.Desktop.csproj` 中显式添加** `<Compile Include>` 或 `<Page Include>`，否则不会参与编译。
- 功能按 `partial class MainWindow` 拆分在多个 `Desktop*.cs` 文件中；主窗口布局为 `DesktopMainWindow.xaml`，主逻辑在 `DesktopMainWindow.xaml.cs` 与 `DesktopMainWindow.Features.cs`。
- 当前桌面版是 WinUI 3 + CefSharp / CEF（独立 Chromium 内核）的单内核架构；`legacy-uwp/` 是旧 UWP 版本归档，旧工程可能无法直接构建。

---

## 测试

测试位于 `Source Code/tests/`：

- **UI 自动化**（PowerShell + UIAutomation）：`ui-smoke`、`ui-toolbar-buttons`、`ui-settings-homepage`、`ui-about-update`、`ui-privacy-vault`、`ui-adblock-blocking`、`ui-extension-import`、`ui-picker-probe`。
- **控制台自测**：`privacy-selftest`（广告 / 跟踪规则）、`vault-selftest`（密码保险库）。

注意事项：

- 请使用 Windows PowerShell 5.1；包含中文的 `.ps1` 脚本需要 UTF-8 BOM（仓库内脚本已带 BOM），否则中文可能被按 GBK 误读。
- `ui-adblock-blocking.ps1` 依赖本机 `python` 启动本地测试 HTTP 服务。
- UI 测试会启动并强制结束浏览器与 `msedgewebview2` 进程，并使用 / 播种真实数据目录 `%LOCALAPPDATA%\ChaoguangHighSpeedBrowser`（部分脚本会清空或改写配置）。**运行前请先关闭正在使用的浏览器窗口。**
- `ui-smoke` 的“首次运行向导”用例存在已知的自动化时序 / 元素过期竞态，可能误报失败；绕过向导直接播种配置的阶段及其余测试通常正常。这是测试脚本的时序问题，不代表产品功能回归。

---

## 数据与隐私

- 浏览器本地优先，用户数据目录为：

  ```text
  %LOCALAPPDATA%\ChaoguangHighSpeedBrowser
  ```

  主要文件 / 子目录包括：`preferences.json`、`bookmarks.json`、`history.json`、`search-history.json`、`read-later.json`、`gestures.json`、`containers.json`、`sync.json`、`protection-stats.json`、`permissions.json`、`containers\{id}\`（各容器独立 profile）、`newtab\`、`logs\`、`error-reports\` 等。

- 默认不向云端上传浏览数据。只有在用户主动使用或配置相关功能时才会联网：WebDAV 同步、局域网快传（仅本地网络 / 本机临时服务）、AI 助手（用户自填接口地址与密钥）、更新检查、错误报告（需令牌才上传 Issue，否则仅本地保存）。
- 密码保险库及其 `.xll` 导出为加密二进制；而 WebDAV 密码、AI 接口密钥等保存在本机 JSON 配置中，请勿将含密钥的配置文件分享给他人。
- 摄像头、麦克风、位置等是网站通过 CEF 请求的系统权限，浏览器自身不主动采集；可在网站请求时允许 / 拒绝（规则记入 `permissions.json`，之后可在“站点权限管理…”中修改），或在 Windows 隐私设置中统一管理。
- 更多细节见[隐私政策](https://blog.medicalstu.cn/PrivacyPolicy.html)与[使用条款](https://blog.medicalstu.cn/TermsOfUse.html)。

---

## 已知限制

- 更新检查对齐 GitHub / Gitee / GitCode 官方 Release；若暂时无法连接更新源（网络问题或访问受限），会给出友好提示并允许手动前往仓库查看。
- 广告 / 跟踪拦截为内置基础规则集，不支持订阅第三方过滤列表、不做页面元素隐藏，暂不提供用户自定义黑白名单。
- 以下能力已完成编译与逻辑实现，但建议在真实环境再验证：局域网快传（手机同 Wi-Fi 与防火墙放行）、WebDAV（坚果云需应用密码且远程目录已存在）、OCR 中文语言包、容器 Cookie 隔离、页面内鼠标手势与超级拖拽。
- Windows Hello 在未打包（unpackaged）桌面应用中可能不可用，会自动回退到主密码；“阻止所有 Cookie”为每次导航后尽力清除。

---

## 作者与许可

开发者：XLL小绿绿（GitHub `xllgreen` / Gitee `xll04` / GitCode `XLL111`）。本项目完全开源、永久免费，基于微软开源的 WinUI 3、Windows App SDK 与 WebView2 等技术构建，并以 [MIT 许可证](LICENSE) 发布。

---

<a id="english"></a>

# Chaoguang High Speed Browser

[中文](#晁光高速浏览器-chaoguang-high-speed-browser) · **English**

A local-first, open-source Windows desktop browser built with WinUI 3 + CefSharp / CEF (an independent Chromium kernel). It includes built-in ad/tracker blocking, an encrypted password vault, container tabs for multi-account isolation, a read-later library, mouse gestures and super drag-and-drop, LAN file transfer, and WebDAV sync.

- Repositories: [GitHub](https://github.com/xllgreen/Chaoguang-High-speed-Browser) · [Gitee](https://gitee.com/xll04/chaoguang-high-speed-browser) · [GitCode](https://gitcode.com/XLL111/Chaoguang-High-speed-Browser/releases)
- Privacy policy: <https://blog.medicalstu.cn/PrivacyPolicy.html>
- Terms of use: <https://blog.medicalstu.cn/TermsOfUse.html>
- Changelog: [CHANGELOG.md](CHANGELOG.md)

> Status: v1.0.3 was officially released on GitHub / Gitee; current version is **v3.0.0 (codename lithium)**, preserving all previous features and adding a tech-style first-run intro, a minimal first screen, and interface language selection. The in-app updater can switch between the official GitHub / Gitee / GitCode Releases.
>
> Kernel note: since v1.0.3 the desktop app uses an independent CEF (Chromium Embedded Framework) kernel and no longer requires WebView2 Runtime. The built-in CEF extension engine supports CRX unpacking, `manifest.json` content scripts, `chrome-extension://` resources, and common `chrome.*` APIs; the bundled NovaBay CRX and `.crx` import work, with both MV2 (background scripts/pages, webRequest) and MV3 (service workers, declarativeNetRequest) supported. User scripts (globally allowed by default) remain available for page customization.

## Features

- **Browsing**: multi-tab with drag reordering, tab hover preview, tab search, mute, picture-in-picture; background tabs auto-hibernate only after at least 5 minutes away from the active page to free memory, with manual "Hibernate all background tabs" / "Wake all hibernated tabs" commands, a 💤 marker, and a fade-in on resume; smart address-bar suggestions (bookmarks/history/search plus Baidu suggestions); site-info security icon; enhanced reading mode with a progress bar, adjustable font size / line spacing, eye-care / light / dark themes and full-page text-to-speech; in-page find bar; full-page/viewport screenshots with annotation and offline OCR (Windows.Media.Ocr), whose results can be copied, translated/spoken, or saved as a read-later note; font size, per-site zoom, forced dark mode (always or scheduled), HTTPS upgrades, and secure DNS (DoH).
- **Downloads**: right-side slide-out download sidebar with completion notifications; multi-threaded chunked acceleration (8 parallel ranges when the server supports them, with automatic single-stream fallback), plus pause/resume/cancel.
- **Privacy & security**: built-in ad/tracker blocking using local domain and URL-path rules (enabled by default; not a third-party extension or subscription engine), block log and protection report; distinct privacy windows; AES-GCM + PBKDF2 password vault with master password / Windows Hello, encrypted non-plaintext `.xll` export/import, Edge/Chrome CSV import, autofill and a strong-password generator; clear browsing data by time range and cookie policies; site permissions (camera, microphone, location, notifications, etc.) checked against local rules (`permissions.json`)—a match is applied without a prompt, sensitive permissions on non-secure http pages are denied by default, and saved grants can be reviewed/changed via "Site permissions…" in the main menu; error reports stay local unless an upload token is configured.
- **Knowledge, sync & accounts**: read-later with local full-text search and reader view; container tabs with an isolated CEF RequestContext and profile directory per container, customizable color dots, and a right-click "Move to container" command to move a tab between account environments (pinned tabs are kept; disabled in private windows); account-free config sync over WebDAV (e.g. Jianguoyun, using an app password) with a three-way conflict dialog on upload—keep local and overwrite remote, restore remote locally (the current config is first saved to sync history), or cancel—so nothing is silently overwritten; LAN quick transfer via a temporary local web site and QR code for phone/PC file exchange; mouse gestures, super drag-and-drop, and tab hover preview; optional AI side assistant using an OpenAI-compatible endpoint (disabled and sends nothing until configured; no built-in API key), with quick actions (summarize page / translate selection / explain code) and questions and answers shown as separate chat bubbles.
- **First run & language**: v2.0.0 Annual replaces the first-run screen with a full-screen tech intro (glow, rotating orbit, sweep beam, progress bar) and a single-line tagline, followed by a 4-step minimal wizard for language (简体中文 / 繁體中文 / English / 日本語), homepage, search engine, theme, startup behavior and optional AI setup; the language choice is persisted and applied to both the UI and the CEF kernel, and can be changed anytime under "Settings → Search & appearance".
- **Updates & config**: update checks aligned with GitHub/Gitee/GitCode Releases; `.exe`/`.msi` install directly while `.zip` packages are updated manually; JSON config import/export.

## Install

The release is a self-contained **win-x64** package: .NET 8, the Windows App Runtime, and the independent **CEF (Chromium Embedded Framework)** runtime are bundled; no system WebView2 Runtime or Edge installation is required.

- **Installer (recommended)**: download `ChaoguangBrowser-Setup-3.0.0.exe` from the Release assets and run the wizard (generated with Inno Setup; supports choosing the install directory, Start-menu shortcuts and uninstall). The installer is currently **unsigned**, so Windows SmartScreen may warn "Windows protected your PC" on first run—click **More info → Run anyway** to continue; if security software blocks it, verify the download source before allowing it.
- **Portable**: or download/use the `ChaoguangBrowser-win-x64/` folder, extract it and run `Chaoguang.Desktop.exe` directly. User data is stored locally (see "Data & privacy"); nothing is written to the install registry and the folder can be deleted as a whole.

## Build from source

Requirements: Windows 10 19041+ / Windows 11 x64, Visual Studio 2026 with .NET desktop and Windows App SDK/WinUI workloads (or the .NET 8 SDK plus Windows App SDK). CEF binaries come from the CefSharp.WinForms.NETCore NuGet package.

1. Open `Source Code/ChaoguangBrowser.sln` — **not** the legacy UWP solution under `Source Code/legacy-uwp/`, which is archived.
2. Choose `Debug`/`Release` and `win-x64`, then run `Chaoguang.Desktop`.

From the repository root:

```powershell
# Debug build
dotnet build "Source Code/Chaoguang.Desktop.csproj" -c Debug

# Self-contained publish (using the built-in publish profile)
dotnet publish "Source Code/Chaoguang.Desktop.csproj" -c Release -p:PublishProfile=ChaoguangBrowser-win-x64
```

You can also specify the runtime and output directory explicitly (the installer script reads this publish folder by default):

```powershell
dotnet publish "Source Code/Chaoguang.Desktop.csproj" -c Release `
  -r win-x64 --self-contained true `
  -o "Source Code/bin/Publish/ChaoguangBrowser-win-x64"
```

The published files land in `Source Code/bin/Publish/ChaoguangBrowser-win-x64/`; zip that folder to distribute a portable build.

### Building the Windows installer (Inno Setup)

1. Publish the self-contained Release build first and confirm the output is in `Source Code/bin/Publish/ChaoguangBrowser-win-x64/`.
2. Install [Inno Setup](https://jrsoftware.org/isinfo.php) (v6 or v7).
3. Compile the installer script from the repository root (adjust the ISCC path to your installed version):

   ```powershell
   & "C:\Program Files\Inno Setup 7\ISCC.exe" "Source Code/installer/ChaoguangBrowser.iss"
   ```

   Alternatively, double-click `Source Code/installer/ChaoguangBrowser.iss` to open and compile it in the Inno Setup Compiler. The sibling `build-installer.bat` ends with a `pause`, so it suits double-click use, not non-interactive automation.
4. On success the installer is written to `Source Code/bin/InstallerOutput/ChaoguangBrowser-Setup-<version>.exe` (currently `ChaoguangBrowser-Setup-3.0.0.exe`). The version, `AppId`, publisher and default install directory are configured in `ChaoguangBrowser.iss`; **do not change `AppId` after release**—it is the fixed identity Windows uses to recognize upgrades of the same product.

Because `EnableDefaultItems=false`, every new `.cs`/`.xaml` file must be registered explicitly with `<Compile Include>` / `<Page Include>` in `Chaoguang.Desktop.csproj`. The current desktop app is a single CefSharp / CEF (independent Chromium) kernel; `legacy-uwp/` is the old UWP codebase kept for reference only.

## Tests

UI automation (`ui-*.ps1`, PowerShell 5.1 + UIAutomation) and console self-tests (`privacy-selftest`, `vault-selftest`) live in `Source Code/tests/`. Chinese `.ps1` files must be UTF-8 with BOM; `ui-adblock-blocking.ps1` requires local `python`. UI tests launch and force-kill the browser and use/seed the real data folder `%LOCALAPPDATA%\ChaoguangHighSpeedBrowser`, so close any running browser before running them. The first-run-wizard portion of `ui-smoke` has a known automation timing/staleness race that can produce false failures; this is a test-harness issue, not a product regression.

## Data & privacy

Data is stored locally in `%LOCALAPPDATA%\ChaoguangHighSpeedBrowser` (`preferences.json`, `bookmarks.json`, `history.json`, `search-history.json`, `read-later.json`, `gestures.json`, `containers.json`, `sync.json`, `protection-stats.json`, `permissions.json`, per-container profiles under `containers\{id}\`, `logs\`, `error-reports\`, etc.). Browsing data is not uploaded by default. Network features—WebDAV sync, LAN transfer, the user-configured AI endpoint, update checks, and token-gated error-report upload—only activate when you configure or use them. Vault exports (`.xll`) are encrypted binaries; WebDAV/AI secrets in local JSON config files are not encrypted, so do not share those files. Camera/microphone/location are site permissions requested through CEF—the browser does not collect them itself; allow or deny at the prompt (the rule is saved to `permissions.json` and can be changed under "Site permissions…"), or manage them centrally in Windows privacy settings. See the privacy policy and terms of use for details.

## Known limitations

Update checks are aligned with the official GitHub/Gitee/GitCode Releases; if the update feed is temporarily unreachable (network issues or access restrictions), the app shows a friendly message and lets you visit the repository manually. Ad/tracker blocking is a built-in basic rule set without third-party filter-list subscriptions, element hiding, or custom allow/block lists. LAN transfer, WebDAV, OCR language packs, container cookie isolation, and in-page gestures/super-drag are implemented at the compile/logic level and benefit from real-world verification. Windows Hello may be unavailable in unpackaged desktop apps (the app falls back to the master password), and “block all cookies” is enforced on a best-effort basis after navigation.

## Author

XLL小绿绿 (GitHub `xllgreen` / Gitee `xll04` / GitCode `XLL111`). Open source and free of charge; built with WinUI 3, the Windows App SDK, and CefSharp / Chromium Embedded Framework. Licensed under the [MIT License](LICENSE).
