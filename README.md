# Oh My Hyper Connect

使用 C#、.NET 10 和 WinUI 3 开发的 Windows 小米互联客户端。

## 下载与运行

适用于 Windows 10 版本 2004（19041）及以上的 x64 系统。可在 [Releases](https://github.com/weijianxian/oh-mi-hyper-connect/releases) 获取正式版，或在 [Windows x64 工作流](https://github.com/weijianxian/oh-mi-hyper-connect/actions/workflows/build.yaml) 中下载成功构建的产物。

- **MSI 安装版**　双击 `*-installer.msi`，默认安装到当前用户的程序目录。安装后可从桌面或开始菜单打开，在 Windows「设置 → 应用 → 已安装的应用」中卸载。
- **便携版**　将 `*-portable.zip` 完整解压到同一目录，运行 `OhMyHyperConnect.exe`。

两种版本均包含 .NET 和 Windows App SDK 运行时。

## 我的设备

电脑和手机接入同一局域网后，在「我的设备」扫码登录手机使用的小米账号。点击右侧页头的设备名切换设备。下次启动会直接打开「我的设备」，显示上次选择的设备，重新认证后即可使用各项功能。退出账号会清除本机设备缓存。

- **发送文件**　把文件拖入右侧内容区即可发送到当前设备，也可以点击「发送文件」，在系统选择器里选好文件后点「发送」。
- **投屏**　在设备卡上点击「开始投屏」，按手机提示确认。独立窗口播放 H.264 画面，随手机横竖屏切换。点击「结束投屏」或关闭窗口即可停止。
- **控制手机**　点击或拖动画面模拟触控，滚轮滚动，右键或 Esc 返回。点击画面后可用键盘输入文字、方向键、回车和退格。中文输入可用底部键盘按钮，确认后发送。底栏还提供返回、主屏幕、最近任务、音量加减和电源短按。音量和电源发送 Android 按键事件，实际响应取决于手机系统。
- **剪贴板互通**　在手机的「互联互通」里开启剪贴板同步，再打开对应设备卡上的开关。连接后在任一端复制文本，即可在另一端粘贴。新设备默认关闭。每台设备会记住自己的开关，重启或断线重连后，通过同账号认证就会恢复同步。手动关闭后保持关闭，退出账号时清除偏好。

剪贴板只同步开启后新复制的纯文本，每条最多 60 KiB（按 UTF-8 计算）。会跳过文件、图片和带有禁止共享标记的内容。为响应手机的全文请求，电脑在内存中最多保留最近 3 条已发送文本，请求有效期为 60 秒。

## 文件互传

- **电脑发送**　把文件拖到目标设备行即可发送。也可以点击设备行展开，点击「添加文件」，核对清单后点击「发送」。每台设备单独保留待发送清单，拖放只发送本次拖入的文件。每次最多发送 1000 个文件。
- **电脑接收**　在手机上选择「设置」中显示的本机名称。在电脑上核对设备和文件清单后点击「接收」。文件直接保存在 Windows 的「下载」文件夹中，同名文件自动改名。
- **传输记录**　查看本次会话的收发进度与结果，或取消进行中的任务。退出账号或关闭应用时结束会话。

## 小米云盘

1. 在左栏打开「小米云盘」，单独扫码登录。应用会读取云盘根目录，确认当前账号的访问权限。
2. 点击「选择文件夹并连接」，选择本机 NTFS 磁盘上的上级文件夹。应用会为此账号创建独立的「小米云盘」子目录。
3. 连接后，文件资源管理器左侧会出现与「此电脑」同级的「小米云盘」。点击名称打开云盘，点击箭头展开子目录。应用里的「打开小米云盘」也会进入该节点。
4. 首次打开文件时按需下载并校验。点击应用里的刷新按钮可更新云端目录并修复缺失的导航入口。

部分文件或目录受保护时，云盘页会显示可用和受保护的条目数。可以继续打开有权限的文件，也可以点「打开小米云服务网页版」查看云盘。刷新时会保留原有占位符，恢复访问权限后再次刷新即可更新。

网桥以只读方式访问云端，本地新增、修改和删除仅影响电脑。遇到本地文件冲突时，请按提示将冲突项移出云盘目录再刷新。

打开仅在云端的文件时需要保持应用运行。退出应用后，下次启动会尝试恢复连接。「断开连接」会移除资源管理器入口和仅在线的占位符，已完整下载的文件保留在本地。「退出云盘授权」还会清除本机保存的云盘登录信息。

## 本地构建

使用 Windows x64、.NET 10 SDK 和 Windows SDK 10.0.26100。在仓库根目录执行以下命令。

```powershell
dotnet restore OhMyHyperConnect.slnx
dotnet build OhMyHyperConnect.slnx -c Release --no-restore
dotnet run --project src/OhMyHyperConnect -c Release --no-build
```

离线测试使用模拟账号、临时目录和回环连接。完成 Release 构建后可单独执行 `dotnet test tests/OhMyHyperConnect.Tests -c Release --no-build`。

## 自动构建与发版

分支推送和拉取请求会触发 Release 构建与离线测试，纯 Markdown 改动会跳过。推送到 `main` 或手动运行工作流时，测试通过后还会生成 MSI 安装包、便携 ZIP 和中文发版说明。

正式发版时，在 [Directory.Build.props](Directory.Build.props) 中设定 `VersionPrefix`，将改动合入 `main`，在对应提交上创建并推送同版本的签名标签。例如版本为 `1.0.0` 时执行以下命令。

```powershell
git tag -s v1.0.0 -m "Oh My Hyper Connect v1.0.0"
git push origin v1.0.0
```

新建的 `vX.Y.Z` 标签通过版本核对、构建、测试和打包后，工作流会将本次生成的两个文件发布到 GitHub Releases。

## 致谢

感谢以下项目为本项目提供的协议资料、代码和实现参考。

- [Aurum807/mi-hyperconnect-lite](https://github.com/Aurum807/mi-hyperconnect-lite) 提供小米互联协议、账号资料、设备发现、双向传输和 Windows 剪贴板的实现参考，采用 [MIT 许可](src/OhMyHyperConnect.Transfer/Protocol/LICENSE.mi-hyperconnect-lite.txt)。
- [GeekFusion/nekodrop](https://github.com/GeekFusion/nekodrop) 提供 C# 版 Lyra 和 MiExpress 互传实现。改编自该项目的代码沿用 [GPL-2.0-only](src/OhMyHyperConnect.Transfer/Protocol/LICENSE.nekodrop.txt)。
- [ZeroFormStudio/HyperClix](https://github.com/ZeroFormStudio/HyperClix) 提供 Lyra、认证、文件互传、剪贴板、手机投屏和键鼠控制的协议定义与实现参考，采用 [MIT 许可](src/OhMyHyperConnect.Transfer/Protocol/LICENSE.hyperclix.txt)。
- [YunZiA/xiaomi-interconnect](https://github.com/YunZiA/xiaomi-interconnect) 提供 MiLink 通知流转的服务通告和消息格式参考，相关字段与验证样本见[手机通知协议](docs/notification-protocol.md)。
- [yyckn/mi-cloud-drive](https://github.com/yyckn/mi-cloud-drive) 提供小米云盘与 Windows 资源管理器集成的设计参考。
- [Guyuepp/xiaomi-drive-go](https://github.com/Guyuepp/xiaomi-drive-go) 整理了小米云盘、相册接口与文件传输流程。
- [ceynri/micloud-cli](https://github.com/ceynri/micloud-cli) 提供小米云笔记和录音的接口字段、分页与下载流程参考。
- [Bouncy Castle for C#](https://github.com/bcgit/bc-csharp) 为高级数据保护和媒体分块读取提供密码算法实现，采用 MIT 许可。
- [System.IO.Hashing](https://github.com/dotnet/runtime/tree/main/src/libraries/System.IO.Hashing) 用于核对云服务记录密钥的 CRC32，采用 MIT 许可。
- [TalAloni/SMBLibrary](https://github.com/TalAloni/SMBLibrary) 1.5.8.1 为独立的 SmbReader 工具提供手机共享目录只读访问，采用 [LGPL-3.0-or-later](src/SmbReader/LICENSE.SMBLibrary.txt)。
- [mirrorpulse/cfsharp](https://github.com/mirrorpulse/cfsharp) 提供 Windows Cloud Files API 的 C# 封装和按需同步示例。
- [WiX Toolset](https://github.com/wixtoolset/wix) 用于生成 Windows Installer 安装包。
