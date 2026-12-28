# 更新日志 / Changelog

本项目遵循 [语义化版本](https://semver.org/lang/zh-CN/)，版本格式为主版本号.次版本号.修订号。

## [3.0.0] - 2026-12-28

内部项目名称 **lithium**。在 v2.0.1 基础上新增书签管理器升级、标签页组、上网时长统计、历史与下载精细管理，并完成启动提速与原生界面视觉统一；`AppId` 保持不变，可从旧版平滑升级。

### 新增 / Added

- **书签管理器升级**：文件夹分组与持久化（含空文件夹）、搜索、编辑标题/网址/文件夹、文件夹重命名与删除、Chrome / Edge / Firefox 标准 Netscape HTML 导入导出，书签栏文件夹下拉菜单。
- **标签页组**：新建分组、6 色着色、加入/移出、折叠/展开、整组关闭与会话持久化。
- **上网时长统计**：按域名与按日统计、今日概览与周/月/年总结（每个周期带柱状统计图与上一/下一周期）、站点排行、每日提醒阈值。
- **历史与下载精细管理**：历史侧边栏与完整历史页按站点/时间筛选、单条删除、清除筛选结果；下载页清空已完成记录（不影响进行中任务与已落盘文件）。
- **关于页开源致谢**：加入 [Liquid Glass](https://github.com/bilalgursen/liquid-glass)（MIT 许可）开源项目链接。

### 变更 / Changed

- **启动速度与首屏**：提前应用主题与窗口居中、首页导航先于扩展初始化、CEF 宿主先定位再显示并增加不透明品牌占位层，消除启动黑屏；按需截图节流避免正常浏览时的周期性抓屏开销。
- **原生界面统一**：工具栏与地址栏指针/聚焦反馈、书签栏图标化、Toast 动效、更多菜单图标规范化、选中态主题化；内置新标签页支持浅/深主题与增强毛玻璃；下载/历史/AI 抽屉动画与材质统一，代表性弹窗统一卡片外壳。
- 版本号统一更新为 `3.0.0`，内部项目名称更新为 `lithium`（`AppInfo`、`.csproj`、`ChaoguangBrowser.iss`、关于页与首次进入向导）；`AppId` 保持不变。

[3.0.0]: https://gitcode.com/XLL111/Chaoguang-High-speed-Browser/releases

## [2.0.1] - 2026-12-26

维护版本：新增 GitCode 下载源并同步版本元数据。

### 新增 / Added

- **GitCode 更新/下载源**：设置 →「更新与配置」的「更新源」新增 `GitCode 源`，对应发布页 `https://gitcode.com/XLL111/Chaoguang-High-speed-Browser/releases`，通过 `https://api.gitcode.com/api/v5/repos/XLL111/Chaoguang-High-speed-Browser/releases` 读取 Release 与资产直链；关于页同步加入 GitCode 仓库链接。
- **错误报告目标对齐**：`ErrorReporter.Source` 为 `gitcode` 时使用 `CHAOGUANG_GITCODE_TOKEN` 上传到 GitCode Issue，避免误投 GitHub / Gitee。
- **关于页特别支持**：在 Qoder 下新增 CodeBuddy 链接；「关于我们」入口统一到设置侧栏，移除更多菜单中的重复项。

### 修复 / Fixed

- **Edge 风格扩展与弹层 Z 序**：扩展拼图菜单改用独立 `MenuFlyout`，带 `default_popup` 的扩展锚定工具栏图标下方，无 popup 的扩展触发 `chrome.action.onClicked`；打开「更多与设置」及扩展菜单时不再隐藏网页，独立 Popup 提升为 `HWND_TOP`。
- **设置页遮挡与黑条**：窗口内 `ContentDialog` 使用仅在前台更新的网页快照垫底并暂隐 CEF 宿主，快照优先 `PrintWindow` 并校验非黑，避免设置被网页盖住或出现左上角黑条。
- **窗口居中**：移除把物理像素误当作 DIP 的 `ClampWindowToDisplay()`，并同步 `WINDOWPLACEMENT.RcNormalPosition`，窗口稳定居中于工作区。
- **标题栏透明条**：标题栏与窗口底色改为不透明并同步原生caption按钮配色，不再透出桌面；启动地址栏同步事件提前订阅，避免地址停在 `about:blank`。
- **网页区域对齐**：CEF 宿主改用 `ClientToScreen` 客户区原点计算位置，避开 WinUI 不可见 resize 边框，正常窗口与最大化窗口下网页均与上方工具栏对齐且不超出窗口框体。
- **引导按钮与布局**：所有向导按钮（含启动跳过、上一步、下一步、完成与预设按钮）统一纯白背景并覆盖 WinUI 按钮状态资源；按窗口高度限制步骤滚动区，防止小窗口/高 DPI 下页脚按钮被压扁。
- **个人资料错误**：加入单实例 Mutex 与已有窗口激活、Singleton 锁清理及损坏 `Local State` / `Preferences` 自动备份重建，避免多开或配置损坏触发 Chromium「发生个人资料错误」。
- **网页焦点快捷键**：CEF 键盘处理器转发浏览器级快捷键（Ctrl+W/T/L 等），网页获得焦点时仍可正常关闭/新建标签与聚焦地址栏。

### 变更 / Changed

- **标签休眠**：后台标签离开当前页面至少 5 分钟后才自动休眠（含测试环境变量下限），检查周期 30 秒；设置说明同步更新。
- **网页速度与内存**：启用 200 MB 磁盘缓存、同站点共享渲染进程、单页 V8 堆上限 512 MB、禁用后台网络请求，并恢复后台标签定时器节流以降低 CPU / 内存占用。
- 版本号统一更新为 `2.0.1`（`AppInfo.Version`、`.csproj`、`ChaoguangBrowser.iss`、关于页与首次进入向导）；`AppId` 保持不变，可从旧版平滑升级。

[2.0.1]: https://gitcode.com/XLL111/Chaoguang-High-speed-Browser/releases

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
