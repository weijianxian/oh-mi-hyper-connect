# Oh My Hyper Connect

使用 C#、.NET 10 和 WinUI 3 开发的 Windows 小米互联客户端。

## 文件互传

让电脑和手机连接同一局域网，在「文件互传」中扫码登录手机使用的小米账号。

- **电脑发送**　在「发送到」选择已通过同账号认证的设备。拖入文件或点击「添加文件」，再点击「发送」。每次最多选择 1000 个文件。
- **电脑接收**　在手机上选择「设置」中显示的本机名称。在电脑上核对设备和文件清单后点击「接收」。文件直接保存在 Windows 的「下载」文件夹中，同名文件自动改名。
- **传输记录**　查看本次会话的收发进度与结果，或取消进行中的任务。退出账号或关闭应用时结束会话。

## 本地构建

使用 Windows x64、.NET 10 SDK 和 Windows SDK 10.0.26100。在仓库根目录执行以下命令。

```powershell
dotnet restore OhMyHyperConnect.slnx
dotnet build OhMyHyperConnect.slnx -c Release --no-restore
dotnet run --project src/OhMyHyperConnect -c Release --no-build
```

离线测试使用模拟账号、临时目录和回环连接。完成 Release 构建后可单独执行 `dotnet test tests/OhMyHyperConnect.Tests -c Release --no-build`。

## 致谢

感谢以下项目为本项目提供的协议资料、代码和实现参考。

- [Aurum807/mi-hyperconnect-lite](https://github.com/Aurum807/mi-hyperconnect-lite) 提供小米互联协议、账号昵称与头像查询、设备发现和双向传输的实现参考。
- [GeekFusion/nekodrop](https://github.com/GeekFusion/nekodrop) 提供 C# 版 Lyra 和 MiExpress 互传实现。改编自该项目的代码沿用 [GPL-2.0-only](src/OhMyHyperConnect.Transfer/Protocol/LICENSE.nekodrop.txt)。
- [ZeroFormStudio/HyperClix](https://github.com/ZeroFormStudio/HyperClix) 提供 Lyra、认证和文件互传的 Protobuf 协议定义，采用 [MIT 许可](src/OhMyHyperConnect.Transfer/Protocol/LICENSE.hyperclix.txt)。
- [yyckn/mi-cloud-drive](https://github.com/yyckn/mi-cloud-drive) 提供小米云盘与 Windows 资源管理器集成的设计参考。
- [Guyuepp/xiaomi-drive-go](https://github.com/Guyuepp/xiaomi-drive-go) 整理了小米云盘接口与文件传输流程。
- [mirrorpulse/cfsharp](https://github.com/mirrorpulse/cfsharp) 提供 Windows Cloud Files API 的 C# 封装和按需同步示例。
