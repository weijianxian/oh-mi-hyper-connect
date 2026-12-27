# Oh My Hyper Connect

使用 C#、.NET 10 和 WinUI 3 开发的 Windows 小米互联客户端，支持互联及云盘功能。

<p align="center">
<img src="https://socialify.git.ci/weijianxian/oh-mi-hyper-connect/image?custom_description=%E5%8E%9F%E7%94%9F+%C2%B7+%E9%AB%98%E6%95%88+%C2%B7+&description=1&font=JetBrains+Mono&forks=1&issues=1&language=1&logo=https%3A%2F%2Favatars.githubusercontent.com%2Fu%2F33548986&name=1&owner=1&pattern=Plus&pulls=1&stargazers=1&theme=Auto" alt="oh-mi-hyper-connect" width="640" height="320" />
</p>

> [!WARNING]
> 本项目仅用于学习和研究，禁止用于商业用途。请勿在未经授权的情况下访问他人账号或数据。
> 本项目和 小米公司、米家、MIUI、HyperOS 等品牌无关，未经授权不得使用相关商标。
> 如需使用小米云盘或其他服务，请遵守小米官方的使用条款和隐私政策。
> 如有侵权，请开 issue 联系删除
<p align="center">
  <a href="https://github.com/weijianxian/oh-mi-hyper-connect/releases/latest">下载稳定版</a>
  ·
  <a href="https://github.com/weijianxian/oh-mi-hyper-connect/actions/workflows/build.yaml">下载最新构建</a>
  ·
  <a href="https://github.com/weijianxian/oh-mi-hyper-connect/issues">反馈问题</a>
</p>

## 目前支持的功能

 - [x] 局域网文件互传（同一小米账号下的设备间）
 - [x] 手机投屏与控制（同一小米账号下的设备间）
 - [x] 剪贴板互通（同一小米账号下的设备间）
 - [x] 小米云相册（浏览、预览和保存照片与视频原件）
 - [x] 高级数据安全（通过小米信任设备验证后，可查看云相册中的加密照片和视频）
 - [ ] 小米云盘
 - [ ] 小米云服务的日历、笔记等
 - [ ] 虚拟摄像头
 - [ ] 更多功能

## 截图

| 文件互传 | 手机投屏 |
| :--------: | :--------: |
| ![文件互传](./screenshot/file-transfer-diagram.png) | ![手机投屏](./screenshot/screen-mirroring-diagram.png) |

| 小米云相册 |
| :--------: |
| ![小米云相册](./screenshot/cloud-gallery-diagram.png) |

## 快速上手

使用 Windows x64、.NET 10 SDK 和 Windows SDK 10.0.26100。在仓库根目录执行以下命令。

```powershell
dotnet restore OhMyHyperConnect.slnx
dotnet build OhMyHyperConnect.slnx -c Release --no-restore
dotnet run --project src/OhMyHyperConnect -c Release --no-build
```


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
