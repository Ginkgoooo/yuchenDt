# yuchenDt Windows 一键部署工具

面向 Windows x64 的离线桌面工具，用于在一台机器上部署 **Spring Boot JAR + Vue 静态站点 ZIP + Nginx**。工具负责预检、暂存校验、文件切换和受管进程启停；业务是否可用，由运维在浏览器中验收。

## 功能

- 检测本机已有的 x64 JDK 17，不安装 JDK，也不修改系统环境变量。
- 预检 JAR、ZIP 和部署目录。发现端口占用时，报告监听地址和 PID，不结束占用进程。
- 优先按 `SPRING_PROFILES_ACTIVE` 或 JAR 中的 `spring.profiles.active` 选择配置；无法确定单个环境时按 `dev`。预填该环境文件中明确的 `server.port`，不覆盖手填值，也不把预填当作实际监听已验证。
- 从部署专用 Nginx 配置读取前端监听地址和端口。界面改端口只保存端口，下次部署生效，不会改写或重载运行中的 Nginx。
- 先暂存、执行 `nginx -t`，再切换受管文件。若启动失败，只在确认本次进程已退出或未启动时回退；无法核验时保留现场。
- 重开后依据运行记录核验并管理已部署的服务。只有当前目录有可核验、符合停止条件的受管进程时，才启用「停止服务」。

## 使用离线包

1. 下载发布页的 Windows x64 离线包，**完整解压**到可信、可写的本地目录。不要只复制 `yuchenDt.exe`；它需要相邻的 `nginx-1.24.0` 目录。自包含发布版无需另装 .NET 运行时。
2. 提前准备 x64 JDK 17、可用的 Spring Boot JAR、前端 ZIP 和部署目录。ZIP 根目录应直接包含 `index.html`，不要再套一层 `dist/`。
3. 以管理员身份运行 `yuchenDt.exe`，选择制品和部署目录，点「开始预检」。核对前后端端口，并按后端路由选择保留或剥离 `/api` 前缀：后端接收 `/api/users` 就保留，接收 `/users` 就剥离。
4. 核对参数后点「开启服务」。工具会先暂存并校验，再切换受管文件并启动服务。看到「已启动，待人工验收」后，点「打开访问地址」，在浏览器中验证页面、登录和实际 API 请求。
5. 关闭工具窗口不会停止服务。如需停机，请用原交付目录里的工具，选中原部署目录后点「停止服务」。移动或升级工具前，先用原工具停止该实例。旧版部署请保留在原目录，新版使用新的部署目录，不会自动迁移旧版运行记录。

Nginx 默认监听 `127.0.0.1:8858`，只供本机访问。需要内网访问时，只修改交付包 `nginx-1.24.0/conf/deploy-nginx.conf` 的 `listen`，例如 `listen 192.168.1.4:8858;`。如果还要保留 `127.0.0.1`，就在同一个 `server` 块里同时写 `listen 127.0.0.1:8858;` 和 `listen 192.168.1.4:8858;`，两条端口必须相同。内网地址必须是部署机的具体 IPv4，不能用 `0.0.0.0`。

保存后点「开启服务」，不需要手改运行配置或执行重载。「打开访问地址」优先使用内网地址，例如 `http://192.168.1.4:8858`；双监听时，部署机也可以打开 `http://127.0.0.1:8858`。

工具不自动配置防火墙或安装 Windows 服务；「开启服务」不执行 SQL，应用所需的数据库及外部配置须提前准备。由于工具及子进程以管理员权限运行，**只使用来源可信的制品，并确保交付和部署目录不能由不受信任的用户写入**。

## MySQL 增量更新

1. 点击「MySQL 增量更新…」，填写主机、端口、目标库、MySQL 账号和密码。工具通过内置的 MySQL Connector/NET 连接，无需另装 `mysql.exe` 或配置登录名。密码在窗口中遮蔽，不写入配置或日志。
2. 连接回环 IP（如 `127.0.0.1` 或 `::1`）时可不指定 CA，但仍要求 TLS；连接其他地址时须提供 PEM 格式的 CA 证书并验证服务端身份。可先点「测试连接」执行只读的 `SELECT 1`，不需要选择 SQL 文件；连接成功不代表账号拥有运行增量脚本所需的权限。
3. 请按发布要求安排停机或确认可在线执行，并准备备份。选择一个可信的 `.sql` 文件（UTF-8 无 BOM，可用 `DELIMITER`，不可依赖 `SOURCE`、`SYSTEM` 等客户端命令），核对确认框中的目标和脚本再执行。脚本失败或中断不代表数据库没有变化；请先核对已生效的语句再决定如何处理，工具不会自动回退或重跑。

## 从源码运行

在支持 [.NET 10](https://learn.microsoft.com/dotnet/core/install/windows#supported-versions) 的 Windows x64 桌面环境中安装 **.NET 10 SDK**，在仓库根目录执行：

```powershell
dotnet build .\src\yuchenDt.Deploy\yuchenDt.Deploy.csproj -c Debug
```

默认输出目录是 `src/yuchenDt.Deploy/bin/Debug/net10.0-windows/`。项目会自动复制 `deploy-nginx.conf`；仓库不提交第三方二进制。运行前从 [Nginx 官方渠道](https://nginx.org/en/docs/windows.html) 获取 Windows 版，把 `nginx.exe` 和 `conf/mime.types` 放入输出目录的对应位置。当前工具查找的目录名固定为 `nginx-1.24.0`。

```text
src/yuchenDt.Deploy/bin/Debug/net10.0-windows/
├─ yuchenDt.exe
└─ nginx-1.24.0/
   ├─ nginx.exe
   └─ conf/
      ├─ deploy-nginx.conf   # 构建自动复制，保留本项目的模板
      └─ mime.types          # 从 Nginx 分发包复制
```

准备好后运行输出目录中的 `yuchenDt.exe`。Debug 测试版提供独立的「暂存并校验」按钮，只验证前端解压和 Nginx 配置，不切换正式文件或启动服务；Release 发布版不显示该按钮。打包再分发时，保留第三方组件的版权声明及许可证。

## 测试

下面的检查使用模拟文件和子进程，不需要业务 JAR、前端 ZIP、实际部署目录或 MySQL 服务。在仓库根目录执行：

```powershell
dotnet run --project .\tests\yuchenDt.Deploy.FileSwitchChecks\yuchenDt.Deploy.FileSwitchChecks.csproj
dotnet run --project .\tests\yuchenDt.Deploy.ProcessChecks\yuchenDt.Deploy.ProcessChecks.csproj
```

`src/yuchenDt.Deploy/` 包含 WinForms 工具源码和部署专用 Nginx 模板，`tests/` 包含文件切换与进程控制测试。业务制品、构建产物、发布包和运行日志不进入源码仓库。

## 许可证

本项目自有源码采用 [MIT 许可证](./LICENSE)，版权署名为 `Ginkgoooo`。随包的 Nginx、.NET 和 MySQL Connector/NET 等第三方组件遵循各自的许可证；业务 JAR 和前端制品不在本项目的 MIT 授权范围内。

### MIT 许可证中文说明

- 可以使用、复制、修改和再分发本项目源码，也可以商用；MIT 不要求公开修改后的源码。
- 分发软件的副本或实质性部分时，必须保留原版权声明和 MIT 许可声明。
- 软件按现状提供，不附带任何担保。

以上为中文摘要，具体条款以 [LICENSE](./LICENSE) 中的英文原文为准。
