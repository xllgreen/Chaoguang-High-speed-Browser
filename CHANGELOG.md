# 更新日志 / Changelog

本项目遵循 [语义化版本](https://semver.org/lang/zh-CN/)，版本格式为主版本号.次版本号.修订号。

## [2.0.0] - 2026-12-26

内部项目名称 **Annual**。完整保留 v1.0.3 的全部功能（独立 CEF 内核、MV2/MV3 扩展引擎、工具栏与地址栏精简、下载侧边栏、设置左右分栏、站点信息与权限、书签栏与标签栏修复等），并围绕首次进入体验与多语言进行升级。

### 新增 / Added

- **科技感首次进入动画**：全屏深色光效、旋转轨道与星点、扫描光束、品牌 Logo 缩放淡入与进度条，首屏仅保留品牌名、`2.0.0 · ANNUAL` 与一行标语，不再堆砌大段说明；可随时点击「跳过」。
- **界面语言设置**：首次进入向导第一步即选择语言，支持简体中文 / 繁體中文 / English / 日本語，选择写入 `preferences.json` 并同步到 .NET UI 文化、Windows 应用语言与 CEF 内核 `--lang` / `Locale`；设置面板「搜索与外观」中也可随时切换，核心界面、向导与会话恢复对话框即时生效。
- **精简 4 步向导**：语言 → 主页与搜索引擎/主题 → 启动与界面 → 可选 AI 助手；移除原快捷键长列表（仍可在设置中自定义）。

### 变更 / Changed

- 版本号、`.csproj`、安装包文件名与关于我们统一为 `2.0.0`（`Annual`）；安装包 `AppId` 保持不变，可从旧版平滑升级。

[2.0.0]: https://github.com/xllgreen/Chaoguang-High-speed-Browser/releases/tag/v2.0.0

## [1.0.3] - 2026-12-25

围绕工具栏精简、独立 Chromium 内核替换与设置信息架构进行的体验版本。

### 内核变更 / Kernel

- **切换至独立 CefSharp / CEF（Chromium Embedded Framework）内核**：彻底移除 `Microsoft.Web.WebView2` 依赖，随程序分发 CEF 原生 Chromium 二进制（`libcef.dll`、`chrome_elf.dll`、`CefSharp.BrowserSubprocess.exe` 等），不再依赖系统 WebView2 Runtime 或 Edge。
- **CEF 兼容层**：新增 `Source Code/CefCompat/`（`CefWebView`、`CefWinUiHost`、`CoreWebView2Shim`、`CoreTypes`），以 WinForms 承载 CefSharp 并作为子 HWND 嵌入 WinUI 3 页面区；保留容器隔离配置、站点权限、Cookie、并行下载、广告拦截、用户脚本、截图/OCR、打印 PDF 等能力。
- **独立 CEF 扩展引擎（MV2 + MV3）**：新增 `CefExtensionEngine` / `CefExtensionRuntime` / `CefExtensionBackgroundHost`，实现 CRX2/CRX3 解包、`manifest.json` 解析、`content_scripts`（matches / exclude_matches / run_at / css / js）注入、`chrome-extension://` 自定义方案资源服务（含 `web_accessible_resources` 与 HTML 页面桥注入）、MV2 `background.scripts` / `background.page` 与 MV3 `service_worker` 隐藏后台上下文、跨上下文 `chrome.runtime.sendMessage` / `chrome.storage` 共享存储、`declarativeNetRequest` 静态与动态规则、MV2 `webRequest` 拦截、`alarms` / `tabs` / `scripting` 等常用 API 兼容桥；内置 NovaBay CRX 与 `.crx` 导入均可加载，扩展右键菜单、左键 popup 浮层、选项页、站点访问范围与启停策略全部生效。同时支持 MV2（background.scripts / background.page、webRequest 拦截）与 MV3（service_worker 后台上下文、declarativeNetRequest 静态与动态规则、alarms、tabs、scripting），页面增强也可继续使用「用户脚本与网址改写」（默认全局允许）。

### 新增 / Added

- **扩展右键菜单与站点访问权限**：工具栏扩展右键提供「网站访问权限（仅在单击时允许 / 允许在当前网页使用（按当前网页主域名）/ 允许在所有站点上使用）」「扩展选项」「从晁光高速浏览器中删除」「从工具栏取消固定」「管理所有扩展」「查看Web权限」「站点权限管理…」；访问范围真实控制扩展内容脚本与扩展资源的注入，Web 权限可在权限管理器中调整。
- **扩展左键浮层**：单击固定扩展显示内嵌 CEF popup 页面的浮层，不再新开标签页；原扩展详细信息内容整理进「管理扩展」页面。
- **全局用户脚本默认允许**：浏览器级注入默认开启，可在设置「浏览增强」中开关；扩展详情页「允许用户脚本」显示真实状态。
- **扩展详情页平台限制说明**：站点访问权限、允许访问文件 URL、收集错误、允许用户脚本、检查视图等项目后附「?」Tooltip，说明 CEF 扩展引擎支持范围、平台限制与替代方案。
- **站点信息 Tooltip 增强**：锁图标补充证书、权限、Cookie 三项信息，点击浮层同步展示。

### 变更 / Changed

- 删除独立「前往」按钮，保留地址栏内回车图标与 Enter 键；「设置」并入单一「...」菜单；「搜索记录」并入地址栏聚焦下拉；「100% 缩放」默认隐藏（缩放非 100% 或从菜单打开时显示）；「主页」按钮默认隐藏，可在设置中开启。
- 书签栏数据源加载时过滤无效条目；无收藏时整条书签栏自动收起，默认关闭，避免空白占位。
- 「添加新标签页」与「关闭标签页」补齐 AutomationId / AutomationName，关闭按钮常驻可见且启用；标签关闭按钮与 Ctrl+W 共用同一处理逻辑并防止重复关闭。
- 下载中心由居中浮层改为从窗口右侧滑出的侧边栏。
- 设置面板改为左右分栏（左侧分类导航、右侧内容区），「关于我们」置于最末分类。

### 兼容与升级说明

- 应用内版本、`.csproj` 版本、安装包版本与文档统一为 `1.0.3`；`AppId` 保持不变，可从旧版平滑升级。

[1.0.3]: https://github.com/xllgreen/Chaoguang-High-speed-Browser/releases/tag/v1.0.3

## [1.0.1] - 2026-12-15

首个 GitHub / Gitee 正式发布版本，基于 WinUI 3 + WebView2 的 win-x64 自包含桌面浏览器。本次发布同步推出 Inno Setup 安装包，并进行以下功能增强与修复。

### 新增 / Added

- **后台标签休眠与唤醒**：后台标签闲置约 15 分钟自动休眠以释放内存；主菜单提供“休眠全部后台标签”与“唤醒全部已休眠标签”，休眠标签带 💤 标识，恢复时有淡入动画。
- **站点权限管理**：摄像头、麦克风、位置、通知等权限请求先按本地规则（`permissions.json`）判定，命中即生效、不再弹窗；非安全 http 页面的敏感权限默认拒绝；可通过主菜单“站点权限管理…”查看与修改授权。
- **增强阅读模式**：顶部阅读进度条、字号 / 行距调节、护眼·亮·暗主题，以及基于 `speechSynthesis` 的全文朗读（TTS）。
- **OCR 结果操作**：离线 OCR 识别结果可一键复制、翻译 / 朗读，或存为稍后读笔记；同时修复空白结果导致的文本截取越界问题。
- **AI 助手快捷动作**：侧边助手新增“总结本页 / 翻译选中 / 解释代码”快捷入口，提问与回答以独立气泡展示。
- **容器自定义颜色与移动标签**：容器可自定义标识颜色；标签右键“移动到容器”可在多账号环境间转移页面（固定标签保留，隐私窗口中禁用）。
- **WebDAV 冲突三选一**：上传配置时若检测到远端更新，提供“保留本地并覆盖远端 / 以远端为准还原到本机（还原前自动存入同步历史）/ 取消”三种选择，避免静默覆盖。
- **Inno Setup 安装包**：新增 `ChaoguangBrowser-Setup-1.0.1.exe`（win-x64 自包含，内置 .NET 8 与 Windows App Runtime），支持选择安装目录、开始菜单快捷方式与卸载；同时保留免安装文件夹分发方式。安装包未做代码签名，首次运行如遇 SmartScreen 提示请选择“更多信息 → 仍要运行”。

### 变更 / Changed

- README 中英双语文档更新：功能特性、下载安装、源码构建与出包步骤、数据与隐私说明、发布状态与已知限制均同步至 v1.0.1。

### 兼容与升级说明

- 应用内版本、`.csproj` 版本与安装包版本统一为 `1.0.1`。
- 安装包 `AppId` 保持不变（`79BFA3F5-17D4-4F85-8519-E69717123DB8`），可从旧版平滑升级或卸载。
- 需要 WebView2 Runtime（Windows 11 自带，较新 Windows 10 通常已内置）。

[1.0.1]: https://github.com/xllgreen/Chaoguang-High-speed-Browser/releases/tag/v1.0.1
