# 服务配置

本版本的雪花 ID 结构仅支持全新业务数据库；日志使用本机独立 SQLite。配置和兼容性说明见 [本机日志与雪花 ID](local-logs-and-snowflake-ids.md)。

[返回文档索引](README.md)

Webmail 会话期限、草稿恢复、缓存和投递升级详见[会话与投递升级说明](session-delivery-upgrade.md)。

邮件收发、回执和会议配置详见[邮件协作接口与部署说明](webmail-mail-features.md)。要保留原 SMTP 收信上限，请为 `Storage:MaximumMessageBytes` 额外预留 2048 字节用于服务端邮件头。

多机部署新增 `Node` 节点预算与心跳、`Storage:Provider=File` 和共享挂载保护，完整参数和示例见[分机部署](distributed-deployment.md)。下文角色预算分摊适用于未启用节点模式的部署。

## 资源与性能

管理后台“全局设置 → 资源与性能”提供七个内存预设。点击预设会填充表单，所有数值仍可修改；偏离预设时显示“自定义（基于某档位）”，可恢复预设或撤销未保存修改。档位表示部署环境的规模，不是进程内存硬限制，也不保证相应吞吐。保存后 SMTP、IMAP、Worker 自动应用，无需重启；降低限制时已建立连接与正在投递的任务继续完成，新工作按新上限进入。新安装默认 1 GB；升级后若尚未选择档位，继续使用原有设置，页面显示“尚未选择档位”。

| 档位 | 缓存预算 | 单项上限 | 并行投递 | SMTP 连接 | IMAP 连接 |
|---|---:|---:|---:|---:|---:|
| 512 MB | 4 MiB | 512 KiB | 1 | 8 | 16 |
| 1 GB | 8 MiB | 1 MiB | 2 | 16 | 32 |
| 2 GB | 16 MiB | 2 MiB | 4 | 32 | 64 |
| 4 GB | 32 MiB | 4 MiB | 8 | 64 | 128 |
| 8 GB | 64 MiB | 8 MiB | 16 | 128 | 256 |
| 16 GB | 128 MiB | 16 MiB | 32 | 256 | 512 |
| 32 GB | 256 MiB | 32 MiB | 64 | 512 | 1024 |

常用参数为缓存总预算、单项缓存上限、Worker 并行投递数、SMTP 与 IMAP 连接上限。高级参数为配置检查周期、强制刷新周期、缓存加载并发、超预算规则查询批次，预设默认值分别为 3 秒、60 秒、2、64。预算与限制均须为正整数，单项上限不得超过总预算，强制刷新周期不得短于检查周期；加载并发范围 1–32，查询批次范围 1–512。保存的完整参数在重启后恢复；仅提交档位 ID 的旧版 API 请求仍应用对应预设。

单进程 `run all` 共享表中预算。单机拆分时 SMTP 占 50%，IMAP 占 25%，Worker 占 18.75%，API 占 6.25%。2 GB 档分别为 8、4、3、1 MiB。开启自适应调度时也使用档位预算。显式配置的分布式节点按各节点独立计算。资源设置接口 `GET/PUT /api/v1/settings/resources` 分别需要 `settings.read`、`settings.manage`，状态接口 `GET /api/v1/settings/resources/status` 需要 `settings.read`。

进程预算内，单进程和 IMAP 的配置快照占 50%，FETCH 元数据占 25%。SMTP 和 Worker 的配置快照占 75%。剩余部分供诊断和辅助缓存使用，独立 API 的全部额度供诊断和辅助缓存使用。按角色给 Webmail 邮件头、入站偏好和文件夹、MX 能力分别分配剩余额度的三分之一、六分之一、十二分之一，封顶 2 MiB、512 KiB、256 KiB。剩余额度不足 16 KiB 时只保留诊断。缩容时辅助缓存清空重建，FETCH 逐出超出部分。关闭配置缓存不重新分配它的额度。

`usage.cacheAllocation` 返回各项分配。缓存占用为估算值，连接、TLS、密码验证、DKIM 签名器、SQLite 页缓存、运行时和 MIME 解码等需要另外预留内存。未选择资源档位时，邮件角色使用 `ConfigurationCache:SizeLimitBytes`，独立 API 和 CLI 使用该值的四分之一。

### 后台任务与对象池

| 参数 | 默认值 | 作用 |
|---|---|---|
| `Database:ContextPoolSize` | `32` | 每进程最多保留的空闲数据库上下文数，范围 1–4096。超出时仍可创建活动上下文；不是数据库连接数或业务并发上限。修改后重启。 |
| `BackgroundServices:SentCopiesEnabled` | Worker / `run all` 为 `true`，其余为 `false` | 是否启动已发送副本后台处理。没有 Worker 的独立 SMTP / IMAP 部署，需要在其中一个进程显式开启。 |
| `BackgroundServices:ProcessWakeEnabled` | `true` | 同机进程之间的投递和邮箱变更通知。确认只运行一个邮件进程时可设为 `false`，进程内通知继续工作。分进程部署建议保留开启。 |

搜索补全、TLS 报告和业务维护任务由 Worker / `run all` 启动；收信证书的定时预加载只在 SMTP / IMAP / `run all` 启动。按需调用的管理服务和插件适配器仍可解析。

各进程保留自己的日志写入与诊断采集，共享同一本机日志文件时通过持有 `<日志文件>.maintenance.lock` 的排他句柄选出一个清理负责人；退出后其他进程自动接替（性能清理检查约 10 秒，普通保留期清理最长约 5 分钟）。锁文件不应在服务运行时删除。不同机器、容器或不同日志文件分别清理，不依赖远端 Worker。以上调整不需要新增数据库迁移。

配置文件中显式写入的更低 `Smtp:MaximumConnections` 或 `Imap:MaximumConnections` 仍作为安全上限，因此页面的请求值与服务上报的实际值可能不同。资源参数不会改变邮件大小、附件限制、重试次数或租约时长。512 MB 档适合 SQLite 单进程；同机运行 MySQL 和全部拆分进程需要额外内存。状态一般每 30 秒上报，90 秒未上报显示“未收到上报”。

## 连接与登录保护

“邮件安全 → 连接与登录保护”可配置 SMTP 发信与 IMAP 登录失败封禁、每 IP 连接频率和同时连接数，以及记录容量和 TLS／登录前超时。默认启用：15 分钟内失败 5 次封禁 30 分钟；普通 SMTP 收信、SMTP 认证发信、IMAP 的每分钟连接额度分别为 120、60、60。SMTP 登录封禁不会阻断普通入站投递。共享出口 IP 的用户共用额度，配置时应考虑其正常并发。

防护记录只保存在各邮件服务进程的有界内存中，进程或副本之间不共享，重启后清空。后台保存会随配置检查自动应用，页面按进程显示应用状态；现有 `SmtpAbuse` 配置在尚未保存新防护设置时继续决定 SMTP 登录失败阈值。`GET/PUT /api/v1/security/connection-protection` 分别需要 `firewall.read`、`firewall.manage`；状态接口 `GET /api/v1/security/connection-protection/status` 需要读取权限。应用层限制可减少密码爆破及连接耗尽，但公网带宽耗尽需要网络入口防护。

## 后台与端口

使用 `mailserver config admin-path /ops-example --config mailserver.json` 设置管理入口。请将示例前缀替换为自选值，可使用英文字母、数字、下划线和连字符，可用斜线分段。命令更新 JSON 文件中的 `AdminServer.PathBase`，重启 API 或一体化服务后生效。`mailserver config admin-path clear` 可恢复默认入口。

配置后，在原有的 `/admin`、`/api/v1`、`/swagger` 之前加上前缀，并同步修改健康检查和 API 客户端的地址。反向代理应完整转发带前缀的路径。公开的 MTA-STS 策略继续使用标准地址。

```json
{
  "AdminServer": {
    "BindAddress": "127.0.0.1",
    "Http": {
      "Enabled": true,
      "Port": 8080
    },
    "Https": {
      "Enabled": false,
      "Port": 8443,
      "RedirectHttp": true
    }
  }
}
```

后台至少要启用一个端点。HTTP 适合回环开发；生产应启用 HTTPS。若后台通过非回环 HTTP 访问，页面会显示安全警告。

SMTP 和 IMAP 每个端点也可以配置绑定地址：

```json
{
  "Smtp": {
    "Endpoints": [
      {
        "Address": "0.0.0.0",
        "Port": 25,
        "Security": "StartTls",
        "RequireAuthentication": false
      },
      {
        "Address": "0.0.0.0",
        "Port": 587,
        "Security": "StartTls",
        "RequireAuthentication": true
      }
    ]
  }
}
```

`Security` 支持 `Plain`、`StartTls` 和 `ImplicitTls`。旧版 `ImplicitTls` 配置仍然兼容。SMTP 25 可以宣告 STARTTLS，但默认不提供客户端认证；若要关闭服务器间 STARTTLS，可把 25 端口显式设为 `Plain`。

SMTP 客户端认证支持 `AUTH PLAIN` 和 `AUTH LOGIN`。Thunderbird 通常可直接使用完整邮箱地址作为用户名。

## 开发测试收件箱

在本机开发或单个 CI 实例中，可以启用独立的 SMTP 捕获端口。该功能默认关闭，适用于 CLI 的 `run api` 和 `run all`。

```json
{
  "DevelopmentInbox": {
    "Enabled": true,
    "SmtpPort": 2526
  }
}
```

捕获端口只监听 `127.0.0.1`，应用在同一个主机或容器内连接该端口，使用明文 SMTP。捕获的内容保存在当前 API 进程的内存中，到期清理，重启即失效。SMTP 服务只接受已分配的临时地址，每次发送面向一个测试收件箱。

CI 可使用仅授予 `development.inbox.manage` 权限的 API Key。API 请求携带 `X-Api-Key`，读取和删除还需要创建时返回的 `X-Test-Inbox-Key`。

1. 向 `POST /api/v1/development/inboxes?ttlSeconds=600` 创建本次运行的收件箱。响应包含 `id`、`address`、`key`、`expiresAt`、`smtpHost` 和 `smtpPort`。有效期支持 10–3600 秒，默认 600 秒。
2. 让被测应用使用返回的 SMTP 地址和端口，将测试邮件发送到 `address`。
3. 请求 `GET /api/v1/development/inboxes/{id}/messages?after=0&waitSeconds=15`，将 `key` 放入 `X-Test-Inbox-Key` 请求头。返回 200 时，可以从 `text` 或 `html` 提取验证码，并断言 `subject` 和 `attachmentNames`。下一次读取把上次返回的 `sequence` 作为 `after`。没有新邮件返回 204，最长等待 30 秒。到期后返回 404。
4. 测试结束后可请求 `DELETE /api/v1/development/inboxes/{id}`，使用相同的请求头提前清理。

每个实例最多同时保留 32 个收件箱。每个收件箱最多接收 16 封邮件，单封大小上限为 1 MiB。正文最多保留 32,768 字符的纯文本和同等长度的 HTML。字段发生截断时，响应的 `truncated` 为 `true`。

## 日志

默认同时输出控制台和彩色关键字，并写入按日期切分的纯文本文件：

```json
{
  "Logging": {
    "LogLevel": {
      "Default": "Warning",
      "MailServer.Api": "Warning",
      "MailServer.Smtp": "Warning",
      "MailServer.Imap": "Warning",
      "MailServer.Worker": "Warning",
      "MailServer.Infrastructure": "Warning",
      "Microsoft.Hosting.Lifetime": "Warning",
      "Microsoft.AspNetCore": "Warning",
      "Microsoft.EntityFrameworkCore": "Warning",
      "Microsoft.EntityFrameworkCore.Database.Command": "Warning"
    }
  },
  "MailServerLogging": {
    "Console": { "Enabled": true, "Color": true },
    "File": { "Enabled": true, "Directory": "logs" },
    "TimestampFormat": "yyyy/MM/dd HH:mm:ss"
  }
}
```

文件日志路径形如 `logs/2026-06-26.log`，每行以本地时间 `yyyy/MM/dd HH:mm:ss` 开头。默认日志级别为 `Warning`，控制台与文件均记录登录失败、警告及错误。已有 `mailserver.json` 若显式配置了 `Information`，请将 `Logging:LogLevel:Default` 改为 `Warning`。排查同步问题时可单独设置 `Logging:LogLevel:MailServer.Imap` 为 `Information`，以查看 SELECT、FETCH 等操作。显式列出的类别使用各自的级别，未指定的类别继承最接近的父类别或 `Default`。若关闭 `MailServerLogging:File:Enabled`，服务仍会输出到控制台。

## IMAP 默认文件夹

新账号默认创建 Thunderbird 友好的文件夹：

```json
{
  "MailboxDefaults": {
    "Folders": [ "INBOX", "Sent", "Drafts", "Trash", "Junk", "Archives" ]
  }
}
```

后台“系统设置”可以修改默认文件夹，一行一个。系统会始终保留 `INBOX` 并放在第一位；已有账号会在下次 IMAP 登录时自动补齐缺失的默认文件夹。

域名级收发信规则可以把命中的邮件移动到已有文件夹。发件副本默认等待客户端 IMAP 上传 60 秒，客户端没有上传时由服务器保存；重复识别窗口默认 15 分钟：

```json
{
  "MailRules": {
    "SentCopyGraceSeconds": 60,
    "SentCopyDeduplicationMinutes": 15
  },
  "Forwarding": {
    "SrsSecret": "由 mailserver init 自动生成的独立密钥",
    "MaxHops": 5,
    "MaxAgeDays": 21,
    "MaxTargetsPerRule": 20
  }
}
```

收信规则可在保留本地副本的同时转发到域内或外部邮箱。外部转发使用带签名的 SRS 信封地址；已有安装应设置至少 32 字节的独立 `Forwarding:SrsSecret`，新配置由 `mailserver init` 自动生成。

## 外发投递

默认使用 `DirectMx`：本机查询收件方 MX 并通过 TCP/25 投递，支持无 MX 时 A/AAAA 回退、多 MX/IP 故障转移、STARTTLS、MTA-STS、DANE、TLS-RPT、DKIM 与退信。系统设置也支持配对一台独立中继，分别启用实时收信与发信。中继通过公网 TCP/25 与外部邮件服务器通信；主服务器主动连接中继的自定义通信端口，邮件、队列及 DKIM 私钥仍留在主服务器。

部署前应确认公网 25 端口、PTR、SPF、DKIM、DMARC 和发信 IP 信誉。使用中继时，25 端口检查针对中继服务器，中继主机名应配置为收信域名的 MX，SPF 需授权中继出口 IP。就绪检查失败会持续告警，但不会阻止域外发。旧配置中的 `Relay` 配置节仍不兼容新的配对机制，服务会拒绝启动。

### 单节点邮件中继

1. 在主服务器的“系统设置 → 邮件中继”保存中继地址（默认通信端口 `18443`）和主服务器可从中继访问的配对地址（默认配对端口 `18444`）。API 进程在创建有效配对邀请后监听该配对端口。生产环境应限制其防火墙来源。
2. 点击“生成配对命令”，把命令复制到中继服务器执行。命令不含密码；运行后按提示输入页面一次性显示的密码。邀请有效期为 10 分钟。
3. 中继服务器使用 `mailserver relay run --port 18443 --smtp-port 25 [--config relay.json]` 启动。中继配置文件可以为空；身份和绑定信息保存在其应用目录的 `security-assets/relay/`。配对同一主服务器可再次执行命令；更换主服务器前先执行 `mailserver relay reset`，保留原中继身份密钥。
4. 测试加密连接，按需要分别启用收信与发信。拆分部署时 API 进程负责配对，SMTP 和 Worker 进程分别维持收信与发信隧道；这些进程必须共享数据库和主服务器的 `security-assets/relay/identity.pem`。

中继不保存邮件正文。主服务器断线时中继对新来的邮件回复临时错误；发信任务留在主服务器重试。解除配对会在线撤销中继绑定并关闭隧道；若中继离线，请在中继服务器执行 `mailserver relay reset` 清除旧绑定。解除配对不会自动把已启用的发信任务改成直连，管理员可以明确关闭发信中继来恢复直连。中继和主服务器的 PEM 身份证书只保存在各自应用目录，不加入系统信任库。

收信容量在主服务器的“系统设置 → 邮件中继”配置并下发到中继，无需编辑中继节点的 `relay.json`。三项默认值分别为 32 条总连接、每个来源 IP 4 条连接和 120 秒无数据活动超时；总连接允许 1–200、单 IP 允许 1–总连接、空闲超时允许 1–3600 秒。小 VPS 可降低并发数。连接时立即应用设置，后续修改约 3 秒内在线更新；降低上限不会中断已有连接。中继离线时主服务器保存设置，重连后再次下发。超限、隧道不可用时新连接收到 `421`，由发件方重试；传输中的连接只在持续无数据时超时，邮件大小仍由主服务器的 `Smtp:MaximumMessageBytes` 控制。中继不会用本地磁盘缓冲邮件。

主服务器与中继节点需要运行相同的隧道协议版本；升级时请两端一并更新，旧版节点会拒绝新版本连接并保持临时不可用，不会以旧配置继续接收邮件。

若主服务器显示“连接中继超时”，先确认中继进程输出了 `Relay listening for paired root on 18443`，再从**主服务器**测试到系统设置中“中继公网主机名或 IP”的 TCP `18443` 连通性。中继成功连到主服务器的配对端口 `18444` 只证明了反向路径可用；正常隧道需要主服务器能访问中继通信端口。检查该主机名解析出的 IPv4/IPv6 地址、中继主机防火墙及云服务商入站规则，并确认中继 `relay run --port` 与系统设置端口一致。

## 域名证书与 DNS

SMTP/IMAP TLS 证书改为按邮件域管理：

1. 在后台“域名”中打开域名详情。
2. 设置连接主机名，例如 `mail.example.com`。
3. 上传 PEM 证书链和私钥，或填写服务器上的绝对路径。
4. 系统验证私钥匹配、有效期、Server Authentication 用途以及 SAN 是否覆盖连接主机名。

TLS 握手会优先按照客户端 SNI 精确选择域名证书；客户端不带 SNI 时，使用 `Certificates:DefaultMailHostName` 指定的默认证书，若只配置了一个域名证书则使用唯一证书。上传的证书和自动生成的 DKIM 私钥保存在 `SecurityAssets:RootPath`，默认是 `security-assets`。

域名详情页还可以：

- 生成 RSA 2048 DKIM 密钥和 DNS TXT 记录。
- 配置并生成 SPF、DMARC。
- 在线比较期望 DNS 与实际 DNS。
- 查看 SMTP/IMAP 的主机、端口、STARTTLS/SSL-TLS 和用户名格式。

## 后台 HTTPS PEM 证书

```json
{
  "Certificates": {
    "Admin": {
      "CertificatePath": "certificates/admin-chain.pem",
      "PrivateKeyPath": "certificates/admin-key.pem",
      "PrivateKeyPassword": ""
    }
  }
}
```

- 证书文件可以包含完整证书链。
- 支持 PKCS#8、RSA PEM 和加密私钥。
- 后台 HTTPS 证书继续使用全局 `Admin` 配置。
- 邮件域证书不再从 `Certificates:Mail` 读取。

## 邮件检索补建与外发连接复用

`MessageSearch:Enabled` 默认开启。升级后先运行 `mailserver db update`，Worker 会自动补建新邮件和历史邮件的预解析检索数据。每批最多 16 封，默认批间等待 1 秒；与大型 MIME 操作共用处理许可，每封邮件保存的检索文本总量最多 512 KiB（UTF-8）。缺失、解析失败、旧版本或不完整记录会回到原文搜索。失败补建在 10 分钟后重试，进程重启可继续；COPY/MOVE 复用原邮件的记录，最终删除原邮件时级联清理。

设置 `MessageSearch:Enabled=false` 可停止补建并恢复原文搜索；保留数据库表和已补建记录。该开关和补建批次、间隔由配置文件控制，修改后重启相关服务。

`MessageSearch:UseCompleteHeaders` 默认开启。解析版本 2 区分完整邮件头与不完整正文：正文超限时，主题和邮件头的未命中也可直接采用检索记录；邮件头本身超限、记录缺失或旧版本仍检查原文。`MessageSearch:CacheDecodedSearchBodies` 和 `UseAsciiSearchNormalization` 默认开启，分别避免一次搜索内重复解码正文，以及对纯 ASCII 文本使用与 Unicode 路径一致的大写转换；含非 ASCII 字符的文本继续采用原有规范化方式。分别关闭开关并重启可恢复对应路径；旧版本服务无法识别的新状态会安全回退原文。

`MessageSearch:UsePersistentSearchStreams` 默认关闭。开启后，可定位的原文搜索流由 MIME 解析器直接引用，避免先复制完整原文到内存；不可定位流沿用复制路径。小内存实测仍出现较大的 Swap 和延迟峰值，因此保留为实验开关。超长正文的解码和规范化仍可能产生较大字符串。

`SmtpConnectionReuse:Enabled` 默认关闭。开启后 Direct MX 按目标域、MX、端口、出口地址配置、HELO 和 TLS 策略隔离连接，并在每次尝试时重新解析目标地址；路由改变后使用新连接。每个目标最多保留一条空闲连接，全进程默认最多四条；默认空闲 30 秒、总寿命 300 秒或发送 50 封后关闭。复用前用 NOOP 检查连接，检查或发送失败后淘汰，不在连接池内自动重发。实时中继与 MTA-STS testing 模式仍按单次连接处理，testing 模式保留逐次握手的证书诊断。关闭开关并重启 Worker 可恢复原连接生命周期。

`EfficiencyDiagnostics:Enabled=true` 可在验收实例中每 10 秒记录进程工作集、峰值工作集、堆大小、累计分配量和各代 GC 次数。默认关闭；它只写日志，不改变邮件处理策略。

## 入站暂存与重操作预算

`Storage:PreparedInboundEnabled` 在普通 Linux 本地目录默认开启。其他平台、要求已有挂载根目录或设置了存储标记文件时默认关闭。显式设置优先。开启后 SMTP DATA 在暂存时计算内容 hash，存储层对同卷文件采用原子移动，避免再写一遍完整原文。重复内容仍复用已有文件；Linux 先核对源文件与目标目录的设备编号；跨设备或不能确认设备时直接沿用校验和复制路径，不依赖 File.Move 的隐式跨卷复制。其他平台保留复制路径。同卷移动失败会重新打开暂存流，继续沿用复制路径。`Storage:InboundTemporaryPath` 默认空，开启后使用存储目录下的 `.incoming`；指定路径应位于同一存储卷。取消、拒收与数据库回滚保留原有清理责任。关闭开关并重启 SMTP 可恢复原暂存路径，既有邮件无需转换。

`Resources:MaximumHeavyOperations` 默认按资源档选择：512mb/1gb 为 1，其余为 2，范围 1–8。入站解析、APPEND 保存及解析、原文 BODY 回退、需要 MIME 解析的 FETCH 和检索补建共用这一预算；连接额度另行控制。前台等待最多 30 秒，等待队列有界且支持取消；后台资源不足时暂停。本机许可释放时直接通知等待者，不轮询等待。不应根据机器总内存直接放大活跃任务数量。

检索补建的持久游标保存在现有 `system_settings` 的 `internal.search.backfill.cursor.v2`，以 `(ReceivedAt, Id)` 推进。当前版本失败记录按重试时间优先处理；扫描结束后循环校验，防止旧版本和较早时间的新记录永久遗漏。新邮件提交后的进程内通知只加速空批等待，非空批仍至少间隔 1 秒。回退旧版无需删除游标或检索数据。

`Imap:NoDelay` 默认 `true`，接受 TCP 连接后禁用 Nagle 等待，避免较小的 TLS/IMAP 分段响应等待对端延迟 ACK。它不改变响应内容、连接额度或重操作额度。设置为 `false` 并重启 IMAP 可恢复原套接字行为。


## 实验性动态资源调节

`AdaptiveResources.Enabled` 默认 `false`，保持既有资源档位行为。启用后固定初始额度为入站16、外发32、重MIME4；`AutomaticEnabled=true` 才根据CPU、Linux cgroup内存余量、GC和数据库延迟调整至32/64/12上限。缓存固定32MiB，`PauseBackfill=true` 暂停检索补建。每秒输出脱敏资源日志，不依赖诊断API。

该配置用于突发实验，不是生产默认。当前内存准入采用每项256MiB保守预留，加512MiB余量；尚未实现可信的逐任务峰值学习。外发解析完成后释放重MIME额度，内存预留到内容释放才归还。后台控制器发出停止请求时，实验编排器必须停止新负载；控制器不自行终止服务。采样失败禁止扩容。

`SmtpConnectionReuse.MaximumIdleConnections` 默认64，允许0～4096条全局空闲连接；`MaximumIdleConnectionsPerKey` 默认8，允许1～64条同目标空闲连接。连接池按目标、路由和 TLS 策略隔离，连接仍有30秒空闲、300秒寿命和50封邮件上限。连接复用默认关闭，需要显式启用；已有配置中写明的旧上限会继续生效。动态并发与连接复用分别控制。应用cgroup4GiB上限不包含独立MySQL或宿主操作系统。

收件路由和发件人授权使用配置版本缓存，最长10秒兜底刷新。TLS 选择复用内存证书上下文，后台每5秒检查证书文件时间戳和长度；证书或配置发生变化后重建上下文。MTA-STS 进程缓存最多10分钟，且不会超过策略自身的到期时间；不存在策略时缓存60秒。

同机拆分运行的 API、SMTP、IMAP、Worker 通过当前系统用户可访问的命名管道广播提交提示，发现目录位于 `Storage:RootPath/.signals`。各角色需要使用相同的绝对存储路径和系统用户。提示有界合并，丢失或 IPC 不可用时仍由数据库轮询恢复；跨机器、不同容器 IPC 命名空间仍使用轮询。


## SMTP 入站有界等待

`Smtp:ActiveMessageWaitMilliseconds` 默认 `2000`。活跃入站额度已满时，在发送 `354` 之前等待释放，避免客户端反复重建连接。等待不接收邮件正文，不占用额外活跃邮件额度；超时或等待队列满仍返回 `451 4.3.2`，保留原配额、连接保护和持久化要求。设为 `0` 可恢复立即拒绝，正值最长限制为30秒。

`Smtp:MaximumWaitingMessages` 默认 `128`，有效范围1–128。它限制等待中的连接，不提高 SMTP 连接总额；取消和服务退出会释放等待位置。

插件排序、启用状态和配置读取复用现有有界配置快照缓存，包含数据库未保存配置的缺失结果。管理端读写绕过缓存，保存事务提交后通知版本变化；其他进程沿用版本轮询和绝对刷新兜底。关闭 `ConfigurationCache:Enabled` 恢复数据库直读。

自动资源模式仍默认关闭。扩容按入站、外发、重MIME轮换，每次只改变一类额度并观察6秒；收信、外发分别统计完成量和P95。宿主CPU达到95%或CPU压力达到20%时暂停扩容，采样缺失禁止扩容；已知内存危险仍触发安全停止。256MiB重操作预留仍为保守兜底，尚未做真实成本学习，不能将其当成实际内存消耗。


## 2 GB 单机邮件缓存

升级前备份主数据库，在维护窗口停止写入，用新版 CLI 执行 `mailserver db update`，再恢复服务。SQLite 和 MySQL 的 `SingleHostIndexes` 迁移增加文件夹分页、有效 UID、ModSeq、待投递和租约过期索引。大表建索引需要临时空间。现有资源档位保持不变，2 GB 机器可在资源与性能中选择轻量档。

| 配置 | 默认值 | 用途 |
| --- | ---: | --- |
| `MailCache:MetadataSlots` | 32768 | cache/cache.db 中 mail_derivatives 表，单条含校验最多 8 KiB，7 天过期 |
| `MailCache:FileSlots` | 1024 | cache/mime-v1 中的邮件详情和小附件，单条最多 256 KiB，12 小时过期 |
| `MailCache:SearchMiB` | 128 | cache/search.db 中的 FTS5 正文索引，按数据库页数限制，7 天过期 |

每项设为 0 可停用对应读写，重启相关进程生效。同机各角色需使用相同工作目录和配置才能共享数据。目录要限制为服务账号可访问。邮件摘要、正文和附件可能含敏感内容，缓存没有额外加密，删除邮件不会立即抹去这些派生副本。现有 cache.cleanup 任务回收过期项。清除全部派生副本时先停服，仅清空 mail_derivatives 表和 mime-v1 文件，保留登录缓存及其代际记录。

前两类缓存的默认有效载荷上限各约 256 MiB，按需写入。哈希槽冲突时新记录覆盖旧记录，读取时核对完整键摘要和内容校验和。实际占盘还包含 SQLite 空闲页、WAL、登录缓存、文件头和临时文件，删除行不会自动缩小数据库文件。缩减槽数后，旧文件在过期清理前仍会占用空间。磁盘不可用或数据超限时回源。磁盘缓存读取和写入各进程合计最多两个并发操作，摘要后台队列最多 64 条，繁忙时允许丢弃缓存写入。运行统计见 /api/v1/settings/cache/runtime，仅反映当前 API 进程。

Webmail 热邮件头预算随档位调整，最高 2 MiB。收信提交后异步填充摘要，历史邮件第一次访问时补齐。正文与附件目录按需生成，支持定位的附件按原文区间解码。IMAP 只读 FETCH 按邮箱版本复用序号定位信息，写命令直接查主库。MySQL 事务前的偏好和文件夹提示共用最多 512 KiB，锁定后重新读取。无效收件人的有效期至多 5 秒，最多使用配置缓存的八分之一。同优先级 MX 可参考两分钟内成功连接的 TLS 和 PIPELINING 能力，仍重新验证本次连接。

启用 SMTP 暂存优化时，未登录且需要身份验证的连接预留 128 字节，验证后写回 Authentication-Results 并重新读取文件计算最终摘要。长头部、跨文件系统或不支持快速移动的情形保留复制路径。默认 .incoming 目录内超过临时文件保留时间且至少 24 小时的遗留暂存文件由清理任务回收。自定义暂存路径由运维管理。


### IMAP 全文搜索

`MessageSearch:Enabled` 开启时，后台任务将完整、版本匹配的规范化正文写入独立的本地 SQLite FTS5 三元组索引。历史记录在主回填空闲时每批最多 8 封，从新到旧读取已有索引，无需重新打开原始邮件。使用率接近上限时暂停补历史数据。定期清理过期内容或在容量压力下淘汰较早的记录。日志、临时文件和 SQLite 空闲页可能增加实际磁盘占用。下调容量不会自动收缩已有文件。

IMAP BODY 和 TEXT 按已授权邮箱快照筛选结果，TEXT 仍检查邮件头。少于 3 个 Unicode 字符、超过 512 个 UTF-16 代码单元、超过 8192 个候选项、索引缺失、记录不完整、并发搜索占满或 SQLite 不支持 trigram 时沿用主库和原文搜索。每进程最多两个全文索引查询同时使用候选集。Webmail 的列表筛选语义不变。

`MailCache:SearchMiB` 设为 0 可禁用本地全文索引。该库含可读的邮件正文，必须和原始邮件一样限制访问。停用不会删除旧数据。需要彻底移除时停止相关进程，仅移除 search.db 及其对应 WAL 和 SHM 文件。不要删除共享登录缓存 cache.db。

### 外发与 SMTP

外发领取任务在到期队列中最多额外查看 32 项，按收件域轮转取任务。窗口外的域仍需等待。完成操作用 2 毫秒收集并发请求，每批最多 16 项。成功与失败分开提交，成功项按租约所有者和尝试次数批量更新。延迟、失败逐条带租约条件更新，共用事务。批量提交冲突时退回单项提交。每个收件人仍有独立的结果、投递记录和通知。

SMTP DATA 正文仅合并缓冲区内完整的普通行，点号、终止符、不完整行和超限行由逐行路径处理。头部名称按 ASCII 字节比较。以上 P1 改动不新增主库迁移。
