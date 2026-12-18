# T2 廊道空调远程控制

面向登机桥工控机与 USR-IO424T-EWR V2 网络 IO 的两级远程控制系统，使用 C# 和 .NET 10。Server 与 Bridge 可发布为携带运行时的 32 位单文件 EXE。

## 架构

```text
MongoDB 航班/桥配置 -> Server API <- 长连接/HMAC -> 工控机中转程序 -> Modbus TCP 或 COM4/RS-485 -> USR-IO424T
```

- 服务器监听工控机主动连接，维护登机桥在线状态并只提供 JSON REST API；前端单独部署。
- 工控机轮询 DI1，通过 DO1 控制新增并联启动回路，通过 DO2 控制串联于原启动回路的常闭继电器。
- Server 从 MongoDB `ac_remote_bridge_config` 读取全部桥，通过工控机来源 IP 匹配桥号、机位和传输方式；数据库中的离线桥也会显示在页面。
- 航班联动服务从 MongoDB `coll_flight` 读取进港和出港航班，根据 `stand`、`st`、`et` 自动启停；优先用 `FLID/AFID` 及机号关联过站航班，从进港前持续保持到对应出港后。桥与机位关系以桥配置集合为准。
- 航班调度默认每 `20` 秒读取一次MongoDB，可通过 `--FlightPollSeconds` 调整；前端航班列表仅在打开对应页面时加载，每页50条并每30秒刷新，桥和IO状态仍每3秒刷新。
- 通信帧使用 HMAC-SHA256 验证，HTTP API 使用 `X-Api-Key`。生产环境仍应部署在机场专网/VPN 内，并在反向代理终止 HTTPS。

## 登机桥运行时长统计

- Server 根据 Bridge 上报的 DI1 状态记录每次登机桥运行区间；DI1 连续稳定 `3` 秒才确认切换，避免触点抖动产生虚假记录。
- 明细写入 `ac_remote_bridge_runtime`，月度汇总写入 `ac_remote_bridge_runtime_monthly`；页面“运行时长统计”展示每桥本次、本月和本年运行时长与次数。
- 数据库统一保存 UTC，月度和年度边界按北京时间计算；跨月运行会自动拆分到对应月份，页面以“小时/分钟”显示。
- 工控机或 IO 断线不会直接结束计时。恢复后 DI1 仍为运行则延续原记录；首次有效状态为停止时结束遗留记录并标记异常原因。
- `GET /api/runtime-statistics` 返回所有已配置桥的当月、当年及当前运行统计，正在运行的未结算时长会实时计入结果。
- 当登机桥仍在运行且远程关闭空调成功、DO2回读为切断时，系统在当前运行记录的 `savingSegments` 中开始节省计时；手动关闭标记为 `manual`，航班联动关闭标记为 `automatic`。
- 登机桥停止或DO2提前释放时结束节省区间。累计节省秒数写入明细的 `savedDurationSeconds`，并按北京时间拆分汇总到月度记录的同名字段；统计页面显示本次、本月和今年节省时长。

## 航班联动

- 默认提前 `15` 分钟开启，到达后 `20` 分钟没有新航班时关闭，页面可在 `0-240` 分钟范围内调整。
- 支持每个 Bridge 单独开启/关闭，也支持一键开启或关闭全部当前在线 Bridge。
- 真实数据来自 `monitor_t2.coll_flight`；空调联动使用 `sign_io=A` 进港和 `sign_io=D` 出港中未删除且有机位的航班。
- `flt` 为航班号，`stand` 为机位，`st` 为计划到达时间，`et` 为预计到达时间；`et` 为空时回退到 `st`。
- 航班联动关闭时会发送 `Release`，释放 DO1/DO2 并恢复原登机桥联动控制。

## IO 控制器安全重启

- 自动重启默认关闭，可在页面一键开启或关闭全部桥；开启后，距最近一次尝试达到 `24` 小时的桥进入安全调度。
- 无重启记录的桥会立即进入调度，但只有在当前不在航班保障窗口，且该机位最近已发生的航班事件为出港时才会执行。
- 手动重启也强制执行同一安全检查，与该桥是否开启航班联动无关；航班保障中或无法确认无飞机时直接拒绝。
- Bridge 重启前先释放 DO1/DO2，再通过 Modbus 向 `0x00B3` 写入 `0x0001`；TCP 和 COM4/RS-485 均支持。
- 过程状态和结果写入 `monitor_t2.ac_remote_bridge_restart`，包含桥号、机位、开始/结束时间、耗时、成功与否、手动/自动方式、状态和详细消息。默认 `120` 秒未恢复通信标记为“重启超时”。

## 说明书映射

| 信号 | Modbus 地址 | 功能码 | 含义 |
|---|---:|---:|---|
| DO1 | `0x0000` | `0x01` / `0x05` | 新增远程启动回路；闭合为 `0xFF00` |
| DO2 | `0x0001` | `0x01` / `0x05` | 励磁后使外部常闭触点断开原启动回路 |
| DI1 | `0x0020` | `0x02` | 登机桥运行状态 |
| IO 重启 | `0x00B3` | `0x06` | 释放 DO1/DO2 后写入 `0x0001` |

设备默认 Modbus 地址在说明书示例中为十进制 17 (`0x11`)。`transMethod=TCP` 时使用 Modbus TCP，默认端口 `28899`；`transMethod=serial port` 时使用工控机 `COM4`、Modbus RTU，默认 `9600 8N1`。现场必须核对波特率和设备参数。

## 控制状态机

- `RemoteStart`：仅 DI1 为断开时允许；先释放 DO2，再闭合 DO1。
- `RemoteStop`：先断开 DO1；仅 DI1 有效时闭合 DO2，切断原联动回路。
- `Release`：DO1、DO2 全部断开，恢复登机桥原有联动控制。
- DI1 从停止变为运行时自动释放远程启动；DI1 从运行变为停止时自动释放 DO2。
- 非 `Release` 命令带有限时租约（默认 300 秒，10-3600 秒范围），超时自动释放两路输出。
- 工控机正常退出时尝试释放两路输出。断网/异常断电仍应由电气设计、设备 DO 掉电不保持配置和现场安全规程兜底。

## 构建与单文件发布

安装带 .NET 10 SDK 的 Visual Studio 或独立 .NET 10 SDK：

```powershell
dotnet build T2.ACRemote.sln -c Release
dotnet run --project tests\T2.ACRemote.Tests\T2.ACRemote.Tests.csproj -c Release --no-build

dotnet publish src\T2.ACRemote.Bridge\T2.ACRemote.Bridge.csproj `
  -p:PublishProfile=SingleFile-x86 -o artifacts\bridge

dotnet publish src\T2.ACRemote.Server\T2.ACRemote.Server.csproj `
  -p:PublishProfile=SingleFile-x86 -o artifacts\server
```

发布结果分别只有：

```text
artifacts\bridge\T2.ACRemote.Bridge.exe
artifacts\server\T2.ACRemote.Server.exe
```

EXE 内含 .NET 运行时，不要求目标计算机安装 .NET Framework。

在 Visual Studio 中也可右键项目选择“发布”，然后选择仓库自带的 `SingleFile-x86` 配置文件。

## 独立前端

`frontend` 目录提供无构建依赖的 HTML/CSS/JavaScript 控制台，可部署到 IIS、Nginx 或任意静态文件服务器。开发测试可在仓库根目录运行：

```powershell
python -m http.server 8080 --directory frontend
```

访问 `http://localhost:8080/`，填写 Server API 地址与 API Key。Server 默认允许 `10.1.3.5:8080` 以及本机 `localhost/127.0.0.1` 的 `8080`、`18080` 端口跨域访问，并支持浏览器私有网络访问预检；部署到其他地址时，通过 `--AllowedOrigins=来源1,来源2` 明确配置允许来源。

前端包含“廊桥控制”“航班列表”和“运行时长统计”三个视图。在廊桥列表点击“查看该机位航班”会跳转到航班列表并自动筛选机位；例如 275A、275B 均筛选为 275。航班列表按需加载和分页，浏览器标签进入后台时暂停自动刷新。

## 配置与运行

1. 在 `monitor_t2.ac_remote_bridge_config` 中配置 `bridge`、`stand`、`transMethod` 和工控机 `IP`；`transMethod` 仅支持 `TCP` 或 `serial port`。
2. Server 默认连接 `10.1.11.102:27017`，数据库和集合名已内置。密码不写入仓库，启动前设置：

   ```powershell
   $env:T2AC_MONGOPASSWORD = '<MongoDB密码>'
   .\T2.ACRemote.Server.exe
   ```

   默认业务库和认证库均为 `monitor_t2`，等价于连接串 `mongodb://账号:密码@10.1.11.102:27017/monitor_t2`。如果账号实际创建在 `admin` 库，可追加 `--MongoAuthDatabase=admin` 覆盖。

   当前 MongoDB Server 为 `3.4.x`（wire version 5），因此 Server 固定使用最后仍支持该服务端版本的 C# Driver `2.13.3`。该旧驱动存在 NuGet 安全公告，应用必须限制在机场专网并使用最小权限数据库账号；账号除读取航班和桥配置外，还必须对 `ac_remote_bridge_restart`、`ac_remote_bridge_runtime` 和 `ac_remote_bridge_runtime_monthly` 具有 `find/insert/update` 权限。建议后续升级 MongoDB Server，再同步升级驱动。

   为避免航班轮询扫描大量文档，建议在Studio 3T中确认并创建以下索引（已有等效索引时不要重复创建）：

   ```javascript
   db.coll_flight.createIndex({ sign_io: 1, st: 1 })
   ```
3. 再在各工控机启动 `T2.ACRemote.Bridge.exe`。服务器根据连接来源 IP 匹配数据库配置，不再依赖工控机本地 BridgeId。
4. 需要修改参数时，在 Windows 快捷方式“目标”末尾追加 `--名称=值`，或者设置同名的 `T2AC_名称` 环境变量。例如：

   ```text
   T2.ACRemote.Server.exe --SharedSecret=至少16位共享密钥 --ApiKey=管理密钥 --AllowedOrigins=http://10.1.3.5:8080
   T2.ACRemote.Bridge.exe --ServerHost=10.1.3.5 --SharedSecret=至少16位共享密钥 --IoHost=192.168.10.1 --SerialBaudRate=9600
   ```

   可用参数可通过 `程序.exe --help` 查看。命令行优先于环境变量，环境变量优先于内置默认值。
5. Server API 默认地址为 `http://服务器地址:19002/`，根路径返回 JSON 服务信息，不再提供内嵌网页；Windows 可能需要管理员执行：

   ```powershell
   netsh http add urlacl url=http://+:19002/ user=DOMAIN\service-account
   ```

6. 防火墙仅允许工控机访问 TCP 19001，仅允许管理网访问 TCP 19002；Server 还需访问 MongoDB TCP 27017。

> 兼容性警告：微软不支持 .NET 10 在 Windows 7/Windows Embedded Standard 7 上运行。此 `win-x86` 单文件版本是按用户现有 .NET 10 项目的发布方式生成，必须在目标工控机上完成启动、网络、加密、Modbus、长时间运行和异常恢复测试；不能仅以“能够双击启动”作为投产依据。

REST 示例：

```powershell
$headers = @{ 'X-Api-Key' = 'your-api-key' }
Invoke-RestMethod http://server:19002/api/bridges -Headers $headers
Invoke-RestMethod -Method Post http://server:19002/api/bridges/275/air-conditioner/start -Headers $headers
Invoke-RestMethod -Method Post http://server:19002/api/bridges/275/air-conditioner/stop -Headers $headers
Invoke-RestMethod -Method Post http://server:19002/api/bridges/275/air-conditioner/release -Headers $headers
Invoke-RestMethod 'http://server:19002/api/flights?page=1&pageSize=50' -Headers $headers
Invoke-RestMethod 'http://server:19002/api/flights?stand=275&page=1&pageSize=50' -Headers $headers
Invoke-RestMethod http://server:19002/api/flight-linkage -Headers $headers
Invoke-RestMethod -Method Post http://server:19002/api/bridges/275/flight-linkage/enable -Headers $headers
Invoke-RestMethod -Method Post http://server:19002/api/flight-linkage/all/enable -Headers $headers
Invoke-RestMethod http://server:19002/api/restarts -Headers $headers
Invoke-RestMethod -Method Post http://server:19002/api/restarts/automatic/enable -Headers $headers
Invoke-RestMethod -Method Post http://server:19002/api/bridges/275/restart -Headers $headers
Invoke-RestMethod http://server:19002/api/runtime-statistics -Headers $headers
```

## 投产前必须验证

这是控制真实机电设备的参考实现，不能跳过现场联调和安全评审：

1. 确认 DI1 有效电平与代码中的 `true=登机桥运行` 一致。
2. 确认 DO1/DO2 与端子接线、COM 公共端和外部继电器逻辑一致。
3. 验证软件重启前 DO1/DO2 已释放，且重启、断联、断电恢复后的实际输出状态符合现场安全设计。
4. 分别测试登机桥停止/运行、网络中断、服务器重启、工控机重启、IO 断电和粘连故障。
5. 由电气与安全负责人确认 DO2 切断原联动回路不会绕过消防、急停、检修或其他安全链路。

