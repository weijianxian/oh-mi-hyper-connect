# Oh My Hyper Connect 开发规范

## 目标与范围

这是一个 C#、.NET 10、WinUI 3 的 Windows 原生桌面项目。当前支持同一小米账号下的局域网文件互传、手机投屏和剪贴板互通。小米云盘是独立功能，后续按需接入。项目内使用中文说明，类型、成员和文件名使用语义明确的英文。

## 分层与依赖

解决方案入口是 `OhMyHyperConnect.slnx`。采用单进程、按功能组织的分层架构。箭头表示编译时项目引用。

```text
OhMyHyperConnect (WinUI 3) ────────────► OhMyHyperConnect.Core (net10.0)
             │                                     ▲
             └──► OhMyHyperConnect.Transfer ────────┘
OhMyHyperConnect.Tests ──► Core、Transfer
```

- `src/OhMyHyperConnect.Core` 是应用核心。按功能定义不可变模型、用例、状态转换及外部能力接口。只依赖 .NET 基础库。持有任务状态、取消和生命周期，允许无窗口运行。设备标识、任务标识和显示名分别建模。
- `src/OhMyHyperConnect.Transfer` 是 Windows 小米互联适配器。实现核心定义的账号、传输和设备接口。协议帧、Protobuf 类型、凭据、套接字和磁盘细节封装在模块内。对外只返回核心模型。
- `src/OhMyHyperConnect` 是桌面宿主。在应用入口组装具体实现，用构造函数传递依赖。各功能的 ViewModel 面向核心契约，管理展示状态和命令。窗口代码负责生命周期、系统选择器、拖放、对话框和 UI 线程调度。
- 桌面界面统一用声明式 C# 组合 WinUI 3 原生控件。布局使用对象初始化器和 `Views/Ui.cs` 中的组合方法，数据绑定使用 `nameof` 和 WinUI 的 `SetBinding`。ViewModel 提供可绑定属性，事件与订阅按控件生命周期管理。
- `tests/OhMyHyperConnect.Tests` 使用 MSTest。核心用例通过替代适配器测试，协议使用本地样本、临时文件和回环连接测试。测试不得访问真实账号和用户接收目录。
- 新增云盘时，在 Core 按功能增加用例和所需接口，独立适配器承载云端 API、Cloud Files API 和同步索引，由宿主组装。局域网互传与云盘分别管理授权、重试和任务语义。出现明确复用需求后再提取共享模型。
- 优先在项目内按功能拆分文件。新增项目须有独立的依赖方向、平台约束或部署边界。接口用于隔离外部 I/O 或可替换实现，避免全局服务定位器、通用仓储和跨模块可变静态状态。

## 生命周期与一致性

- 每次登录会话只持有一套发现循环。同一个在线端点最多保持一个接收监听器。停止会话时依次取消、等待任务退出、释放连接与密钥。页面订阅状态时先取得当前快照，取消订阅与停止会话分开处理。
- `Core/Devices/DeviceSession` 按已认证的设备标识持有设备功能。设备离线、退出登录和关闭应用均须等待会话释放。
- 已认证的 PC 主连接最多保留一条同一手机建立的备用 CAST 通道。接受服务后可处理早于 ACK 到达的加密端口请求，关联后每 3 秒发送心跳。点击投屏时优先领取备用通道，仍在握手时最多等 2 秒再主动建立。仅用户操作可开启桌面，等待手机分配桌面端口最多 12 秒。创建时处理数量上限，关闭后继续应答尺寸变化，最多等 5 秒接收 ON_HIDE。OTHER_PC 只监听文件接收。
- WFD 的 RTSP、RTP 和 RTCP 地址取自当前认证连接。发出 SETUP 后保留早到的 UDP 包，收到应答后校验来源，仅向明确协商的服务端口发送探测。PLAY 确认后才交付已校验的媒体包。超时提示区分协商阶段、未收包、源端口不符和格式错误，只记录当前会话的收包状态。
- 每台设备同时只接收一路画面。首帧等待上限为 60 秒，视频 PES 上限为 4 MiB，播放队列最多 6 帧，丢帧后从关键帧恢复。按 PID 处理跨 TS 包的 PES 头，连续计数相同时核对起始标志和载荷再去重。按序向 MediaStreamSource 交付样本，以 SampleRendered 确认首帧。画面只在内存中处理，关闭窗口时释放该设备的投屏通道与播放器。
- 剪贴板须由用户按设备开启，连接成功后才订阅系统变化。宿主在 UI 线程管理监听器，后台读写。仅同步新复制的 UTF-8 纯文本（最多 60 KiB），尊重禁止共享标记，远端写入须防回传。全文请求用内存缓存，最多 3 条、有效期 60 秒。剪贴板内容禁止落盘或写入日志，离线测试使用替代剪贴板。
- 网络、文件和登录操作使用异步 API，贯穿传递 `CancellationToken`。仅 UI 事件处理器使用 `async void`。显式区分主动取消、拒收、超时和失败。重试发现与建连须有间隔，已提交的发送请求和文件写入由用户决定是否重试。
- 每次传输分配唯一 ID，以 ID 路由进度、确认和取消。完成、失败、拒绝、取消是终态。收到对端完成确认或完成本地校验与落盘后方可报告成功。保留已成功接收的文件，清理失败任务自己的临时文件。
- 发现信息只用于定位。发现端点只能启动监听，接收连接校验证书、有效期和账号归属后才通过 `authenticated` 回调公开发送目标。适配器将端点与证书中的完整设备身份绑定，核心与界面按不透明标识选择设备。发送清单前及建立收发逻辑通道时再次核对身份，连接认证失败后移除目标。
- 同一已认证设备上的主动操作共用一个 PC 身份的 Lyra 主连接，最后一个使用者退出时释放。接收文件沿用独立的 OTHER_PC 监听。主连接只允许一个读取循环，逻辑帧按完整通道 ID、SDK 控制帧按本地槽位分发。单个服务的结束和取消只释放自己的通道，主连接断开时取消关联操作。
- Lyra 出站逻辑帧、Networking 和 SDK 的目标槽位取对端声明的 `local`。每条主连接独立递增分配首次 `AuthExchange.kind`，后续应答回显收到的编号。服务确认须加密，允许只含 `Kind=3` 的成功 ACK，非零状态立即结束该通道。
- 协议字段号、字节序和帧格式保持兼容。修改协议时保留可复现的测试向量。Protobuf 代码由构建生成，修改源文件 `.proto`。
- SDK 端口协商在第 4 秒、第 12 秒允许重发同一请求，20 秒超时。仅在已认证的出站文件互传或 CAST 通道等待端口时兼容 HyperOS 的明文 `PeerPortResponse`，须校验控制头和长度、本地槽位、本次请求 ID、非零 SDK ID 和有效端口。媒体地址取自认证连接，出站媒体密钥由本机生成。KCP 媒体通道独立校验并按序重组分片，每条最多 256 片、15 秒，只有关联握手允许明文。

## 本地数据

- 应用私有数据放在当前用户的 `%LOCALAPPDATA%\OhMyHyperConnect` 下。会话和设备私钥用当前用户范围的 Windows DPAPI 保护，完整校验后原子替换。二维码只在内存中展示。日志与错误提示须排除登录票据、私钥、二维码和文件内容。
- 登录恢复只读取本地会话。互传启动后通过 `ITransferAccount.GetProfileAsync` 独立查询当前账号的昵称和头像。资料查询和图片请求使用无登录 Cookie 的客户端，头像仅从小米域名通过 HTTPS 获取。资料只保留在内存中，退出时取消加载并清除。
- 文件默认直接保存到 Windows 的「下载」文件夹。宿主通过 `UserDataPaths.GetDefault().Downloads` 获取系统配置的路径，接收确认、文件写入和打开文件夹共用该路径。
- 接收前取得用户确认。把远端文件名视作外部输入，限制在指定目录内，处理保留设备名、同名冲突、路径分隔符和备用数据流。临时文件与目标文件位于同一目录，检查长度、分块范围和协议提供的摘要，再以禁止覆盖的方式提交。
- `.ref/` 只保存本机参考仓库，主项目应可独立还原、构建和测试。引入第三方代码时核对许可，在来源处保留版本、声明和修改说明，同步维护 README 致谢。提交前排除凭据、收发样本、构建缓存和生成代码。

## 构建和验收

在 Windows x64 使用 .NET 10 SDK，按以下顺序从仓库根目录执行。

```powershell
dotnet restore OhMyHyperConnect.slnx
dotnet build OhMyHyperConnect.slnx -c Release --no-restore
dotnet test tests/OhMyHyperConnect.Tests -c Release --no-build
dotnet run --project src/OhMyHyperConnect -c Release --no-build
```

- 核心逻辑变更应覆盖受影响的状态转换和重试、取消、并发等边界。文件收发涉及同名、空文件、多文件、乱序分块、内容校验或中断时，应覆盖对应回归场景。
- 涉及真机的验收需用户明确授权。记录系统、设备、传输方向和校验结果。报告中明确标出离线测试、窗口验证、真实账号及手机互传各自的验证范围。
- 变更分层、存储路径、构建命令或协议约定时，在同一次变更中更新本文件。

## 构建产物与发版

- `global.json` 选择稳定版 .NET 10 SDK。`Directory.Build.props` 的 `VersionPrefix` 是版本号来源，格式为 `X.Y.Z`。文件版本的第四段为当前提交可达的 `origin/main` 第一父链提交数，计算时使用完整 Git 历史。
- `.github/workflows/build.yaml` 在 Windows x64 上先编译解决方案、运行离线测试，再对 `main`、版本标签和手动构建执行 `.github/scripts/package.ps1`。打包使用 PowerShell 7.4+，WiX SDK 由 `installer/windows/OhMyHyperConnect.wixproj` 通过 NuGet 还原，输出到 `artifacts/`。在 GitHub 托管的临时 Windows 环境中验证 MSI 安装、与便携版的文件一致性及卸载。
- MSI 和便携 ZIP 共用宿主项目 `dotnet publish -c Release -r win-x64 --self-contained true` 的完整输出。维护 WinUI 页面时同步核对 `PublishWinUIResources` 和 `.github/scripts/check-package.ps1`，确保应用 PRI、运行时、图标和许可齐全。升级沿用 MSI 的 `UpgradeCode`，产品版本采用三段式 `VersionPrefix`。
- 仅新推送且与项目版本一致的 `vX.Y.Z` 标签自动创建 GitHub Release。发布作业复用同一次工作流的产物，只有该作业需要仓库写权限。手动运行用于预览。

## Git

- 每次提交聚焦一项改动。正常执行仓库的 pre-commit hook，构建号和格式检查按仓库规则处理。
- 提交信息用单行 `<emoji> <type>: <中文描述>`，英文冒号后加空格。描述具体改动，技术名词保留原文。
- 常用 `✨ feat`、`🐛 fix`、`♻️ refactor`、`🎨 style`、`📝 docs`、`✅ test`、`⚡️ perf`、`🔧 chore`。依赖或 SDK 升级用 `⬆️ chore`。
