# 小米公版互联的手机通知协议

在 Windows「小米互联服务」`2.0.6.644` 中，手机通知的接收入口是 `assistantA2a` 上的 `rpc/call → notif.forward`。Android 发送端在超级小爱 `com.miui.voiceassist` 内置的 `com.aios.osbot` 组件里。消息能否送达，先取决于手机能否识别电脑、为它创建规则，以及当前通知是否符合规则。

| 路径 | 手机上决定是否发送的位置 | 此项目的接收范围 |
| --- | --- | --- |
| 超级小爱 A2A | `ManageNotificationTool`、`NotificationForwardListener` | 在同账号连接上映射 SUID，接收已有规则发来的正文及授权提示。独立客户端的 CloudKit 能力发布和远端规则创建尚未接通 |
| MiLink 通知流转 | `NotificationHandler`、`NotifTransSvcMessage` | 协商、按应用订阅、核对回执、接收局域网正文、退订。样本中 PC 的正文进入云端分支，项目尚未接入该中继 |
| Mirror 投屏消息 | `MainService`、`MirrorNotificationListenerService` | 在手机已经建立的备用 CAST 和用户开启的投屏中被动读取类型 10。独立 Lyra CAST 能否触发原厂监听仍待真机验证 |

第 5 节列出所查发行物和定位符号。以下 JSON 和字节向量使用合成数据。应用层字段取自对应版本的收发实现，动态主题封装按现有 Lyra 实现和兼容项目复原。回环测试覆盖 Windows 客户端收包、状态和显示接口，真机端到端送达仍待验证。

## 1. 主连接及字节布局

手机与 PC 完成同账号认证后，复用已建立的 Lyra Networking 逻辑通道。每条物理连接由一个读取循环解帧。设备同步使用模块 `00`，MessageCenter 主题使用模块 `01`。以下描述从已认证的模块内容开始。

### 设备通告

`NetworkingEnvelope.kind=1` 携带 `sync.device`，`kind=2` 携带 `reply.device`。`NetworkDevice` 的 `device_type=2`、`full_id=3`、`service_version=8`、`services=14`、`short_id=23` 是 **Protobuf 字段号**。`DeviceService` 的字段依次为 `1 name`、`2 app`、`3 data`、`4 status`。可用服务的 `status` 为 `1`。本项目只在用户开启通知后增加以下服务，停用时移除，服务版本递增。

| app | name | data | 依据 |
| --- | --- | --- | --- |
| `com.aios.osbot` | `assistantA2a` | `01 len UTF8(fullSuid)` | 公版原生模块、Windows 服务映射、Android 互联组件 |
| `com.milink.service` | `notifi_trans` | `35 01 01 03` | MiLink 兼容通告 |
| `com.milink.service` | `NotificationTrans` | `35 01 01 03` | MiLink 兼容通告 |
| `pcmanager` | `NotificationTrans` | `35 01 01 03` | MiLink 兼容通告 |

MiLink 的三个兼容通告参考 `YunZiA/xiaomi-interconnect` 的 `src/runtime/service_registration.rs`。手机端 `assistantA2a` 可由 `com.miui.voiceassist` 或 `com.aios.osbot` 声明。服务数据按单字节类型、单字节长度、值解析，最多 32 项，类型 `01` 的 SUID 只能出现一次，长度为 1 至 128 字节。合成手机 `v1:0:phone_example` 的 TLV 为 `011276313A303A70686F6E655F6578616D706C65`。

| 设备 | Continuity / Lyra 设备类型 | 小爱 SUID 类型 |
| --- | --- | --- |
| 手机 | 1 | 0 |
| 平板 | 2 | 1 |
| Mac | 3 | 3 |
| Windows | 4 | 4 |

小爱类型 `2` 表示 IoT。Continuity 短 ID 是 8 个十六进制字符，SUID 格式为 `v1:<类型>:<设备标识>`。公版 PC 使用 `pc_` 前缀的本机标识。本项目从本机已注册的独立 PC 证书身份派生收件地址。手机 SUID 只从当前认证连接的服务快照取得。设备名用于展示。

### MessageCenter 动态主题

主连接通过已认证的 Networking 槽位收件。传输帧类型 4 的首字节为槽位，类型 5 在槽位后另有加密标记。类型 5 限定非零槽位及标记 0 或 1，Networking 仅处理标记为 1 的帧，其他记录直接跳过。

模块 `01` 之后是 `MessageCenterNetworkingFrame`，其 `1 kind=4`、`8 body`、`body.1 raw` 见 [lyra.proto](../src/OhMyHyperConnect.Transfer/Protocol/lyra.proto)。`raw` 先写一个模式字节，再写一条或多条记录。

```text
record       = topicId:u8 | flags:u8 | baseData[flags >> 4] | compactLength | extendData
sequence     = flags & 0x0f
topic header = ff | 0x0s | compactLength | 00 02 | str(topic) | str(src) | count:u8 | str(dst) × count
topic body   = fe | 0x1s | mode:u8 | compactLength | UTF8(JSON)
str(value)   = length:u8 | ASCII(value)
```

`s` 为同一组头和正文共用的四位序号。动态头使用 `FF`，业务正文使用 `FE`。手机发小爱通知时，`raw[0]` 和 `baseData[0]` 都是 `01`，表示 LINK。MiLink 对 PC 的普通消息这两个字节都是 `00`。小爱 APK 声明的静态订阅描述接收服务的注册方式，手机发送时显式提供目标设备列表。剪贴板的静态主题编号为 `02`，同包可包含多个业务记录。

长度按低七位在前编码。0 至 126 使用单字节，127 写为 `FF 00`，128 写为 `80 01`，16383 写为 `FF 7F`。项目发包限制为 16383 字节，接收兼容三字节长度至 20480。接收也兼容以 `FE` 的 `baseData` 直接携带主题名的记录。含寻址字段时校验源和本机目标，截断、序号冲突或模式冲突的整帧丢弃。

MiLink 另兼容明确寻址的 LINK 收件。要求原始主题为 `notifi_trans`，发送方匹配已认证对端，接收方包含本机，双方使用八位十六进制短 ID。模式及单字节 `baseData` 都须为 `01`，指向其他设备、缺失地址或使用别名的 LINK 记录均跳过。发送端继续用普通模式请求订阅。

以下固定向量包含 Protobuf 外层，起始字节 `08 04`，省略外面的 Networking 模块字节。源为 `11223344`，目标为 `A1B2C3D4`，序号为 5，正文为 `{}`。向量用于检查封装，完整业务样本见下一节。

```text
assistantA2a
0804422E0A2C01FF052200020C617373697374616E7441326108313132323333343401084131423243334434FE1501027B7D

notifi_trans
0804422E0A2C00FF052200020C6E6F746966695F7472616E7308313132323333343401084131423243334434FE1500027B7D
```

## 2. 公版小爱 A2A

### 建立转发规则

1. 公版调用 `ensureLocalAgentCard` 和 `setLocalContinuityId`，为本机生成能力文件并补充 Continuity ID。`reconcileLocalAgentCard → notifyLocalChange → triggerSyncAfterNotify` 通知 CloudKit 同步。应用归属为 `com.miui.voiceassist`，同步路径为 `internal_private/files/DeviceProfile`。公版本地映射到 `cloudkit-sync/internal/files/DeviceProfile/device-<SUID 中的冒号替换为横线>.json`。
2. 局域网服务上线时，`updateServiceDataMapping` 从 TLV 建立 SUID 与 Continuity ID 的运行时映射。手机端的 `getRemoteDeviceProfile` 单独读取已同步的能力文件。`ManageNotificationTool.isTargetCapable` 要求该文件存在且 `notifyForwardVersion` 读到的 `A2ANotifyFwd` 是大于等于 1 的数字。仅有服务映射时，这项检查仍会失败。
3. 公版检查在线手机的能力，随后通过 `device_chat` 将用户意图发给手机。订阅或取消时携带本机名称与 SUID。手机的 `manage_notification` 负责解析意图、选择目标、检查监听权限及业务授权、保存规则。`query_rules` 在通知源手机上查询规则。Windows 的 `forwardEnabled` 只是本地偏好。
4. 手机按规则匹配应用和过滤条件，检查锁屏、交互及目标设备投屏状态。锁屏、非交互或目标投屏时才可能转发。分组摘要、空内容、被限制的应用和低优先级通知还会受到过滤。对 PC 的此条转发路径需要 `continuityReachable`。

以下为能力文件中与通知有关的字段摘录。它描述手机判断目标时需要读取的资料。CloudKit 容器有独立权限，公开 SDK 的多应用共享取决于容器配置。本项目尚未获得超级小爱容器的独立接入路径。

```json
{
  "name": "miclaw1.0",
  "version": 1,
  "capabilities": {
    "streaming": true,
    "extensions": [{
      "uri": "urn:miclaw:a2a",
      "params": {
        "deviceId": "v1:4:pc_example",
        "lyraDeviceId": "A1B2C3D4",
        "displayName": "测试电脑",
        "A2ANotifyFwd": 1
      }
    }]
  }
}
```

公版设备聊天使用 `message/stream`，文本位于 `params.message.parts`。`params.metadata` 与 `message` 同级。结果通过 `ssedata` 的 `status-update` 或 `artifact-update` 返回，按 `contextId`、`taskId` 关联。手机可能返回补充询问，收到非空回复本身无法证明规则已生效。下例仅表示查询意图的消息结构。

```json
{
  "linkType": "a2a-task",
  "mid": "PC0001-1",
  "fromDevice": "v1:4:pc_example",
  "toDevices": ["v1:0:phone_example"],
  "envelope": {
    "jsonrpc": "2.0",
    "id": 1,
    "method": "message/stream",
    "params": {
      "message": {
        "kind": "message",
        "role": "user",
        "messageId": "test-message",
        "taskId": "test-task",
        "contextId": "test-context",
        "parts": [{"kind": "text", "text": "查询本机的通知转发规则"}]
      },
      "metadata": {}
    }
  }
}
```

### 手机如何处理订阅

超级小爱在手机内部调用 `manage_notification`。下表是手机内部工具的入参和结果，电脑发给手机的仍是上一节的设备聊天消息。

| 手机端操作 | 结构和行为 |
| --- | --- |
| `action=subscribe` | `message` 为用户原话，`device` 指向单台目标设备，同名时用 SUID。`apps` 可选，填应用显示名列表。新增、修改和停止都使用此操作，手机根据意图更新或删除规则 |
| 等待授权 | 进度消息可含 `status=working`、`msgType=permission`、`stage=notification_forward_permission`、`targetDeviceId` 和 `targetDeviceName`。手机也可单独向电脑发送 `notif.forward.permissionHint` |
| `action=query_rules` | 返回元数据含 `notificationListenerAuthorized`、`businessPermissions` 和 `rules`。单条规则含 `ruleId`、`targetDeviceId`、`targetDeviceName`、`ruleText` 和 `businessAuthorizationGranted` |

判断能否收取时要检查手机通知监听授权、目标设备的业务授权、指向本机 SUID 的规则和当前可达性。手机要求 `andGroups` 中的每一组都通过。组内 `branches` 任一分支匹配即可，分支内所有条件须同时满足。Windows 端选择的包名只控制本机接收范围和 MiLink 订阅。

### 手机发送正文

超级小爱 `um.u.A` 使用 `MessageDataV2`，`msgDataType=1`、`baseData=[01]`、`extendData=UTF8(JSON)`。`MessageOptionsV3` 的 `sendType=0x10080`、`trustedTypes=1`、`dataDispatch=1`，目标列表含对端 Continuity ID。`ss.d.buildDeviceExtra` 构造外层，`ss.f.buildWireJson` 写入 `envelope`。

```json
{
  "linkType": "a2a-task",
  "mid": "ABC123-1",
  "fromDevice": "v1:0:phone_example",
  "fromContinuityDevice": "11223344",
  "toDevices": ["v1:4:pc_example"],
  "envelope": {
    "jsonrpc": "2.0",
    "id": 2,
    "method": "rpc/call",
    "params": {
      "kind": "message",
      "role": "agent",
      "messageId": "synthetic-1",
      "parts": [],
      "rpccallMethod": "notif.forward",
      "rpccallParams": {
        "sourceDeviceId": "v1:0:phone_example",
        "sourceDeviceName": "测试手机",
        "ruleId": "local-rule",
        "forwardId": "nf_fwd_example",
        "notification": {
          "packageName": "test.chat",
          "title": "标题",
          "content": "正文",
          "notificationKey": "synthetic-key",
          "notificationId": -12,
          "notificationTag": "group",
          "timestamp": 12345,
          "postTime": 12344
        }
      },
      "metadata": {}
    }
  }
}
```

`envelope` 可以是对象或序列化后的 JSON 字符串。`fromDevice` 和 `sourceDeviceId` 必须对应当前连接映射出的手机。存在 `fromContinuityDevice` 时核对认证短 ID，`toDevices` 必须包含本机。`mid` 用于传输去重，`notificationId` 可以是负数，`notificationTag` 用于区分同包同 ID 的通知。客户端只从结构化 `notification` 读取所选应用和展示文字。

手机还可能附带 `importance`、`enableFloat`、`subScreenEnabled`、`notificationPhoneType`、`notificationFoldScreenState`、`notificationSupportOutScreen` 和 `verifyCode`。`notif.getAppIcon` 用于应用图标，`notif.click` 用于手机通知交互。本项目只展示文本，忽略操作及附加字段。

## 3. MiLink 兼容路径

### 可选应用来源

用户点击「从手机获取最近应用」后，电脑在已认证的 PC 主连接上单独打开 `com.xiaomi.mirror:RecentApps`。能力通告的数据为 `01`。查询帧为 `48 02 00 00 00 10 01`，头部由类型 72 和四字节小端长度组成，正文是 `ProtoRecentApps`，字段 2 的动作值 1 为查询、2 为应答；动作省略或为 0 且携带 `data` 或 `app_info` 时也按应答处理。响应中 `data.files` 与 `data.labels` 按原始下标配对，较短数组之外只显示包名。仅有 `app_info` 时取其包名。读取完成或取消即关闭此逻辑通道。图标为对应 files 条目的可选 bytes 字段 4，使用内存内的静态 PNG。

这是最近使用的应用列表。手机的 `noti_trans.query` 则只返回当前订阅。预设、已保存的包名和最近应用在电脑端按包名去重。用户选择后才将明确的包名发给手机，空数组、`*` 和 `all` 都没有订阅全部已安装应用的语义。格式参考 `xiaomi-interconnect` 的 `src/services/mirror/recent_apps.rs`，回环样本见 [RecentApps 测试](../tests/OhMyHyperConnect.Tests/LyraLoopbackTests.RecentApps.cs)。

### 订阅与收件

主题名 `notifi_trans`、请求类名 `noti_trans`、发送正文的类名 `noti_post` 拼写不同。`MessageEntity` 以 UTF-8 JSON 编码，使用 `className`、`methodName`、可选的 `data`。

| 顺序 | 方向及方法 | 关键字段 |
| --- | --- | --- |
| 1 | 电脑 → 手机 `noti_trans.exc_key` | 请求本次通知会话 |
| 2 | 手机 → 电脑 `key_callback.success` | `data.result.encryptionNumber`、`data.result.encryptionKey`，失败为 `key_callback.error` |
| 3 | 电脑 → 手机 `noti_trans.ack_key` | `data.enc_number` 回显本次编号 |
| 4 | 电脑 → 手机 `noti_trans.sub` | `data.app_list[]` 包含 `packageName`、`firstInstallTime`，项目请求时填 0 |
| 5 | 手机 → 电脑 `sub_callback.result` | 外层 `data.code=1`，逐应用 `data.result[].appInfo.packageName` 与 `resultCode=1` 同时匹配 |
| 6 | 电脑 → 手机 `noti_trans.query` | `query_callback.result` 返回 `data.code` 与 `data.result[].packageName`，只能收窄已确认的集合 |
| 7 | 手机 → 电脑 `noti_post.trans`、`noti_post.handle` 或 `noti_trans.handle` | `data.message` 含应用包名、通知标识、标题和正文 |
| 8 | 电脑 → 手机 `noti_trans.un_sub` | 换选时发送移除项，停止时发送所有仍在本次订阅内的已提交项，回复为 `un_sub_callback.result` |

三种正文入口共用逐应用确认、设备校验及去重。只展示文字，忽略操作字段。方法名参考 `xiaomi-interconnect` 的 `src/services/notify_trans/mod.rs`。LINK 固定向量和认证回环分别见 [MessageCenter 测试](../tests/OhMyHyperConnect.Tests/XiaomiMessageCenterTests.cs) 和 [通知回环](../tests/OhMyHyperConnect.Tests/LyraLoopbackTests.Notifications.cs)。

首次请求将已选择的包名放进同一个 `app_list`。手机端决定是否对这台电脑弹出授权请求。确认过设备后，新增应用可以直接返回逐项结果。手机没有再次弹窗时，仍以回执中的应用数和实际到达的正文判断进度。

同一连接内保存应用选择时，本机立即停止接收已移除应用，保留其余应用的有效确认。向手机批量退订移除项，再批量订阅新增项，任一时刻只等待一批订阅回执。每次换选递增本地版本，过滤旧回调。协议没有逐批请求号，移除后重选同名应用时，逐项成功后还需后续查询核对。旧查询只影响查询发出后一直保留的应用。关闭时一并清理已经请求但仍在等待回执的应用。回环样本见 [通知订阅测试](../tests/OhMyHyperConnect.Tests/LyraLoopbackTests.Notifications.cs)。

每次查询的核对时限为 15 秒。过期查询仍占用一个回执位置，迟到的回执只能撤销确认。手机随后如有待核对项，电脑再发出新查询。重新协商前已提交的包名也须逐项确认并重新核对。若新旧批次重叠，只有旧包的回执不能结束新应用的等待。手机发出的设备级撤权即使晚于本机换选也立即生效。 点击设备页刷新只核对当前订阅，保留本次展示结果。查询数在同一认证连接上跨订阅保留；有重叠时，回执仅对共同范围执行撤销，收到全部回执后才可发起独立核对。CAST 和独立通知从首片开始记录到达时间，已换选的旧正文在处理前丢弃。

每个包记录本轮订阅首次发出时的单调时间，提前排队的回执不能确认该包。自动查询尚未完成时，手动刷新合并为一次后续查询。主题上的查询撤权回执消耗对应的未答计数，独立 NotificationTrans 的撤权只改变授权状态。撤权后停止该设备的 MiLink 自动恢复，用户在手机恢复权限并手动开关后可重新订阅。已独立授权的 CAST 和小爱仍可在当前连接转发已选应用。

若手机拒绝某一版本的选择，电脑在退订完成后检查期间是否保存了更新的选择。仅在存在未处理的更新时按最新选择重新开始。用户关闭、手机撤权、服务关闭或连接中断时结束。电脑端按应用记录本次会话的通知提交结果，单条提交失败允许后续消息继续到达。

`-1` 表示开关关闭，`-2` 表示需要手机授权，`-3` 表示需重新协商。逐应用 `resultCode=-20001` 表示应用未安装，仅在成功批次中收到唯一、明确属于当前请求的数值回执时展示。未知结果、重叠批次和重复包名保留未确认状态。取消勾选、重协商或经独立通道收到正文后清除相应的未安装标记。

项目每 3 秒重试尚未确认的阶段，通常最多 5 次，等待手机授权时最多 20 次。密钥限于当前已认证连接，结束即释放。正文中的标准 AES-GCM 封套须通过认证，项目也兼容协商后收到的明文字段。

CAST 或小爱先送达某个应用的通知时，只移除该应用的重试需求。例如同时选择微信和 QQ，若第一条微信经小爱到达，QQ 仍可完成 MiLink 协商。混合批次保留原回执窗口，普通等待阶段只在最后一次重试时补发剩余包名。只收到已独立转发应用的回执时，继续等待其余包。小爱的授权提示与 MiLink 等待授权的计时分开处理。已提交的包仍按原范围退订。

```json
{
  "className": "noti_post",
  "methodName": "trans",
  "data": {
    "message": {
      "senderDeviceId": "11223344",
      "targetDeviceId": "A1B2C3D4",
      "packageName": "test.chat",
      "messageNumber": 7,
      "notificationId": -12,
      "notificationKey": "synthetic-key",
      "timestamp": 12345,
      "title": "标题",
      "content": "正文"
    }
  }
}
```

**订阅回执与正文可以走不同路径。** 在所查 MiLink 版本中，`NotificationHandler.lambda$handleNotificationTrans$0` 按订阅设备的 `DeviceSubInfo.deviceType` 分流。`NearbyDeviceHelper.isNearbyWlanSupported` 只对类型 2 返回真。类型 4 的 PC 会走 `transNotificationToRemote → NotificationToCloudClient.sendMessageToCloud`。因此电脑可能收到订阅回执，却一直等不到局域网的 `noti_post.trans`。测试中模拟直发只验证客户端的接收能力。

参考项目的 `services/notify_trans/mipush_cloud.rs` 记录了另一版本的 MiPush 投递格式。`NotificationTransMessage.MessageContent` 外层包含 `plainMessage` 和 `encryptedMessage`。前者提供 `senderDeviceId`、`deviceName` 和 `encryptionNumber`，后者携带整条加密通知。这与上面的局域网 `data.message` 结构分开处理。本项目尚未验证此云端格式在所查手机版本的实际投递。

### 独立 NotificationTrans 通道

手机也可以经 Lyra 逻辑服务主动建立通知通道。参考 `xiaomi-interconnect` 的 `services/notify_trans/rpc_handler.rs`、`session_activity.rs` 和 `runtime/plugins.rs`。接收端在认证 PC 主连接上复核当前服务通告和手机身份，接受信任等级 `0x10`、`0x28`、`0x30`，要求加密服务请求回显对应等级。握手限 30 秒，分片限 15 秒，空闲 10 分钟释放。加密服务请求通过后，内嵌的 `QuickPeerPort` 或提前到达的 `PeerPortRequest` 只保留一份，两种时序都要等到同一通道的 `Kind=3` 加密成功 ACK。分配端口前再次检查设备和本次订阅。

手机已逐项确认的 MiLink 订阅共用一个收件箱。独立通道在媒体关联和分片认证后接收最多 64 KiB 的 JSON 或单个 FromBytes 字节串。正文用原有包名、设备、密钥和去重状态处理。订阅、查询回执及 JSON-RPC 的 `subscribeCallback@1.onResult` 和 `subscribeCallback.onResult` 在此通道只处理设备撤权码 `-1`、`-2`。退订回执还要求当前授权期间确实提交过退订。授权、密钥协商及应用选择仍通过原有主题处理。

## 4. Mirror / CAST

入站 CAST 接受信任等级 `0x10` 和 `0x30`，应答沿用来包的等级，加密服务请求须与同步帧一致。

同账号认证完成后，入站通道收到有效的类型 1 `ProtoHandshake` 时应答一次。字段定义参照 xiaomi-interconnect 的 `src/services/mirror/protocol/messages.rs`。最小入站示例 `01 0B 00 00 00 18 01 22 07 61 6E 64 72 6F 69 64` 表示控制版本 1、系统 android。应答携带本机的 Windows 平台、设备名和 PC 标识，厂商为 OTHER，应用版本以本项目程序集的 X.Y.Z 编码为 XYYZZ。握手、通知及桌面控制共用同一读取循环，握手本身不会开启桌面。

CAST 头是 1 字节类型、4 字节小端正文长度，后接 Protobuf。SDK 包和 CAST 帧边界独立。`10` 是 `ProtoNotification`，`11` 是 `ProtoNotificationInteraction`。`21` 在不同版本中分别表示中继通知和图片同步，本项目跳过此类型。

| 类型 10 字段号 | 字段及线类型 |
| --- | --- |
| 1–4 | `1 string id`，`2 bytes small_icon`，`3 string app_name`，`4 int64 when` |
| 5–8 | `5 bytes large_icon`，`6 string title`，`7 string text`，`8 enum style` |
| 9–11 | `9 bytes big_picture`，`10 string big_text`，`11 repeated string lines` |
| 12 | 重复聊天消息，子字段为 `1 string text`、`2 string time`、`3 string sender` |
| 13 | 重复按钮，子字段为 `1 string id`、`2 string text`、`3 enum type` |
| 14–16 | `14 enum importance`，`15 string group`，`16 bool openable` |
| 17–19 | `17 enum relay_style`，`18 string relay_message`，`19 bool ongoing` |

`id` 为 `<包名>~<有符号十进制 notificationId>`。类型 11 的字段为 `1 type`、`2 message_id`、`3 button_id`、`4 reply_text`、`5 group`，其中 `DELETE_MSG=2`。本项目只定义类型 10 需要的字段。以下带头向量表示 `test.chat~-12`，正文为 `A`。

```text
0A120000000A0D746573742E636861747E2D31323A0141
```

Android 原厂监听随账号组 PC 握手成功、`onPCEmployed → MainService.startNotificationListen` 及手机通知监听授权启动，样本还检查 PC 的 `appVersion >= 3`。消息连接关联 `mirror://<terminalId>/system/message` 与 IDM。能收到 CAST 心跳只能确认通道可用。

本项目的备用通道与活跃投屏共用一个读取任务。帧首字节所在的 SDK 包到达时即固定通知订阅，包内排在桌面更新之后的通知也使用该订阅，未开启时直接跳过。用户点击投屏后继续读取已开始的帧，再处理桌面事件。通知正文上限 1 MiB，展示文字按 UTF-8 校验，忽略图片和按钮。正文依次选取 `text`、`big_text`、`lines`、最后一条非空聊天内容。

三条通道共用每台设备的收件队列。客户端保留最近 60 秒内至多 128 条消息的摘要。小爱按 `mid` 去重，MiLink 结合消息编号、时间和内容判断重发。无版本的消息只和同一标识的最新内容比较。跨通道仅在两秒内合并同一标识、相同内容的相邻更新。 同一应用的 key、带标签 ID 和裸 ID 仅在已校验消息提供唯一对应关系时共用 Windows 标签。带标签 ID 须与 key 同时出现，裸 ID 遇到标签或多个 key 时使用原有标识。关联仅保留最近 60 秒内至多 128 组摘要，换选时收窄到当前可接收的应用，重新协商或结束时清空。

## 5. 样本与验证

| 发行物 | 版本 | 文件 SHA-256 |
| --- | --- | --- |
| Windows `resources/app.asar` | 2.0.6.644 | `59A36382ED1E93BB3F4E6618BD3B23ED6F7920A9059DA3B3E28CA90BBC6122A3` |
| Windows `MiSmartShareDLL.dll` | 随同一安装包 | `518D45E56E48932A49AFCA889126490E3717265471AA49B7CD4675ABADCB0439` |
| `com.miui.voiceassist` | 8.3.40.9022 | `0B8F3641DF9BA562C7DF4CB8F7D1DC5186CCC9C998028C3B4035604F69D5D2D5` |
| `com.xiaomi.mi_connect_service` | 6.0.510.10 | `39DD65FBFF2D7F05D721814CF864E1C123A45B9F0B22B94DB8F3953C866D1D51` |
| `com.milink.service` | 18.2.3.0.2610211842 | `4D4EC36791DCC58B12EFDE494D24D0A5C8C219213433C1F986996C5277F95BD3` |
| `com.xiaomi.mirror` | 18.06.01-26.11.24 | `003F2CF431FBBC9049E60E05FCBEBD42A2245A715CA29FC61C7BE0809EEA69BE` |

复核时可按下列符号定位。字符偏移按 `app.asar` 中的 `dist-electron/main.js` 解码为 UTF-8 文本后计算。DEX 偏移为十六进制。

- Windows 的 `protocol/serializer.ts` 约在 3626510，`agentCard.ts` 在 4138050，`notifForwardHandler.ts` 在 4155018，处理器注册在 4730171，设备聊天在 5169373，`assistantA2a`、TLV 和设备映射在 6902179 至 6911659。`resources/SKILLs/device-collaboration/SKILL.md` 第 164 至 173 行解释手机端管理规则的职责。
- 超级小爱 `classes26.dex` 中的 `NotificationForwardListener.k/p/q` 分别在 `11e0e8`、`11e630`、`11d928`。`classes27.dex` 的 `ss.d.buildDeviceExtra` 在 `471308`、`ss.f.buildWireJson` 在 `472424`、`um.u.A` 在 `4b0f70`、`wm.m.notifyForwardVersion` 在 `4c8520`。
- 手机端订阅见超级小爱 `classes28.dex` 中 `ManageNotificationTool.execute`（`2572d4`）、`handleSubscribe`（`257f20`）、`isTargetCapable`（`25589c`）、`emitPermissionProgress`（`256bfc`）、`buildQueryRulesMetadata`（`25a830`）。工具参数和规则格式还可核对 APK 内 `assets/notification-prompts/description.txt` 和 `filter_prompt.txt`。
- MiLink `classes3.dex` 中 `NearbyDeviceHelper.isNearbyWlanSupported` 在 `371298`，`NotificationHandler` 分流在 `37a258`，云端发送在 `37a368`，`NotificationPostRequest.transNotification` 在 `37b804`，`NotifTransSvcMessage.handleOnServerSubscribe` 在 `38389c`，`publish` 在 `383d84`。
- Mirror `classes2.dex` 中 `MessageManagerImpl.connectToTerminal` 在 `20b9c8`，`NotificationPostMessage.fill` 在 `20e4b4`，`MirrorNotificationListenerService.onNotificationPosted` 在 `2fa950`。

在仓库根目录运行以下离线测试。固定向量、错误目标、撤销、重复消息和跨包均由合成输入覆盖。回环测试使用本地测试账号和模拟手机，经真实 KCP、Lyra 认证和媒体关联进入接收逻辑。测试不依赖这些发行物。

```powershell
dotnet test tests/OhMyHyperConnect.Tests -c Release --filter 'FullyQualifiedName~Notification|FullyQualifiedName~XiaomiAssistant|FullyQualifiedName~XiaomiMessageCenter|FullyQualifiedName~Cast|FullyQualifiedName~Clipboard'
```

对应 [MessageCenter 固定向量](../tests/OhMyHyperConnect.Tests/XiaomiMessageCenterTests.cs)、[小爱 JSON](../tests/OhMyHyperConnect.Tests/XiaomiAssistantProtocolTests.cs)、[MiLink](../tests/OhMyHyperConnect.Tests/XiaomiNotificationProtocolTests.cs)、[CAST](../tests/OhMyHyperConnect.Tests/XiaomiCastNotificationTests.cs) 和 [同账号认证回环](../tests/OhMyHyperConnect.Tests/LyraLoopbackTests.Notifications.cs)。

公开资料包括 [小米 CloudKit 容器与文件同步说明](https://dev.mi.com/xiaomihyperos/documentation/detail?pId=2013) 和 [xiaomi-interconnect 的协议参考版本](https://github.com/YunZiA/xiaomi-interconnect/tree/da220f1eccd7d654d4ef5f1fd87cf990e2e6bd5c)。
