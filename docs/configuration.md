# 服务配置

[返回文档索引](README.md)

## 资源与性能

管理后台“全局设置 → 资源与性能”提供六个内存预设。点击预设会填充表单，所有数值仍可修改；偏离预设时显示“自定义（基于某档位）”，可恢复预设或撤销未保存修改。档位表示部署环境的规模，不是进程内存硬限制，也不保证相应吞吐。保存后 SMTP、IMAP、Worker 自动应用，无需重启；降低限制时已建立连接与正在投递的任务继续完成，新工作按新上限进入。新安装默认 1 GB；升级后若尚未选择档位，继续使用原有设置，页面显示“尚未选择档位”。

| 档位 | 缓存预算 | 单项上限 | 并行投递 | SMTP 连接 | IMAP 连接 |
|---|---:|---:|---:|---:|---:|
| 512 MB | 4 MiB | 512 KiB | 1 | 8 | 16 |
| 1 GB | 8 MiB | 1 MiB | 2 | 16 | 32 |
| 2 GB | 16 MiB | 2 MiB | 4 | 32 | 64 |
| 4 GB | 32 MiB | 4 MiB | 8 | 64 | 128 |
| 8 GB | 64 MiB | 8 MiB | 16 | 128 | 256 |
| 16 GB 以上 | 128 MiB | 16 MiB | 32 | 256 | 512 |

常用参数为缓存总预算、单项缓存上限、Worker 并行投递数、SMTP 与 IMAP 连接上限。高级参数为配置检查周期、强制刷新周期、缓存加载并发、超预算规则查询批次，预设默认值分别为 3 秒、60 秒、2、64。预算与限制均须为正整数，单项上限不得超过总预算，强制刷新周期不得短于检查周期；加载并发范围 1–32，查询批次范围 1–512。保存的完整参数在重启后恢复；仅提交档位 ID 的旧版 API 请求仍应用对应预设。

`run all` 共享表中预算；拆分部署将预算分配给 SMTP 50%、IMAP 25%、Worker 25%，API 不保留配置缓存。多副本按实例各自计算。页面展示在线实例的缓存估算占用／预算合计，并可查看各服务的实际限制、活动连接／投递数量及最后上报时间；过期上报明确标识，不显示内部版本或命中统计。`GET/PUT /api/v1/settings/resources` 分别需要 `settings.read`、`settings.manage`；`GET /api/v1/settings/resources/status` 需要 `settings.read`。

配置文件中显式写入的更低 `Smtp:MaximumConnections` 或 `Imap:MaximumConnections` 仍作为安全上限，因此页面的请求值与服务上报的实际值可能不同。资源参数不会改变邮件大小、附件限制、重试次数或租约时长。512 MB 档适合 SQLite 单进程；同机运行 MySQL 和全部拆分进程需要额外内存。状态一般每 30 秒上报，90 秒未上报显示“未收到上报”。

## 连接与登录保护

“安全 → 连接与登录保护”可配置 SMTP 发信与 IMAP 登录失败封禁、每 IP 连接频率和同时连接数，以及记录容量和 TLS／登录前超时。连接限制始终生效。SMTP 和 IMAP 默认在 15 分钟内登录失败 5 次后封禁 30 分钟。将对应服务的封禁时长设为 0 分钟即可关闭该项封禁，配置生效时会解除该服务已有的登录失败封禁。旧设置若关闭了总开关，SMTP 和 IMAP 的封禁时长均按 0 分钟处理。普通 SMTP 收信、SMTP 认证发信、IMAP 的默认每分钟连接额度分别为 120、60、60，共享出口 IP 的用户共用额度。

IMAP 和要求认证的 SMTP 提交端点会按来源 IP 将 TLS 握手意外断开、登录前读写命令时对端重置或断管计入对应协议的登录失败窗口，与凭据错误共用阈值。普通 SMTP 收信及 Relay 出站重连继续使用各自的连接策略。

防护记录保存在各邮件服务进程的有界内存中，重启后清空。后台保存后，服务在下次配置检查时应用设置。首次保存前，`SmtpAbuse` 配置仍决定 SMTP 登录失败阈值。`GET/PUT /api/v1/security/connection-protection` 分别需要 `firewall.read`、`firewall.manage`。状态接口 `GET /api/v1/security/connection-protection/status` 需要读取权限。

### 邮箱密码登录缓存

单机 `mailserver run all` 默认使用邮箱密码登录缓存。管理后台「系统 → 全局设置 → 缓存优化」可设置有效期，默认 30 秒，范围为 1–31536000 秒，最多缓存 4096 条。保存设置和服务启动时会清空条目。IMAP 和 SMTP 使用同一个认证服务，密码登录成功后按需回填。

缓存目录固定为运行目录下的 `cache`，监控历史写入 `monitor.db`，登录缓存写入 `cache.db`，通过 `AccountLoginCache:TtlSeconds` 指定初始有效期。目录包含加盐密码哈希，应放在仅邮件服务账户可访问的本机磁盘上。同机修改账户的 CLI 命令需使用相同的运行目录，以访问同一份缓存。改密、停用或删除账号、停用域会在写入业务数据库前使相关条目失效。读取缓存失败时，认证回查业务数据库。

登录缓存表只有 `key` 和 `value` 两列。登录条目以邮箱地址为键的一部分，值包含账号 ID、加盐密码哈希和过期时间。升级后首次启动会重建旧格式的登录缓存，登录成功后按需回填。

拆分运行时的密码登录直接查询业务数据库。已有 IMAP 连接继续遵循其会话规则。

## 计划任务执行历史

「系统 → 计划任务 → 执行历史清理」默认每 7 天执行一次，分批删除完成时间超过 7 天的执行记录。执行间隔和批量大小可在任务中编辑，历史保留天数由 JSON 配置 `Maintenance:TaskHistoryRetentionDays` 控制。任务列表会显示下次运行时间，运行中记录和审计日志会保留。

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
3. 中继服务器使用 `mailserver relay run --port 18443 --smtp-port 25 [--config relay.json]` 启动。执行 `relay pair` 或 `relay run` 时，若配置文件不存在，会自动在当前目录生成 `relay.json`，也可通过 `--config` 指定路径。已有配置会保留。身份和绑定信息默认存放在配置文件旁的 `security-assets/relay/`。配对同一主服务器可再次执行配对命令。更换主服务器前先执行 `mailserver relay reset`，中继身份密钥会保留。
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

## 入站发件人认证

`InboundAuthentication:Mode` 默认为 `Observe`。服务器验证未登录入站邮件的 SPF、DKIM 和 DMARC，在服务器日志中记录异常。拟隔离或拒收的结果也会记入安全事件。设置为 `Enforce` 后，DMARC 失败且发件域发布 `quarantine` 或 `reject` 策略的邮件进入「安全 → 邮件隔离区」。管理员可在详情查看认证结果并审核、释放或删除邮件。设置为 `Disabled` 可关闭验证。

`InboundAuthentication:LocalSpoofAction` 控制疑似冒用本机托管域名的邮件，支持 `Record`、`Quarantine`、`Defer` 和 `Reject`，默认为 `Quarantine`。`InboundAuthentication:DeferOnTemporaryError` 默认为 `false`，启用后执行模式下无法完成验证的邮件会收到 SMTP `451`，可稍后重试。`InboundAuthentication:TimeoutSeconds` 默认是 5 秒，支持 1 至 30 秒。

### 邮件追踪号

新受理邮件的雪花 ID 存在 `stored_messages.TraceId`。同一邮件的多收件人投递和重试共用此 ID。多个服务器共用数据库时，在每台服务器的 JSON 配置中设置不同的 `Snowflake:MachineId`（0 至 127，默认 0）。同机同角色运行多个实例时，为实例分配不同的 `Snowflake:ProcessSlot`（0 至 7，同一机器上的所有进程组合须唯一）。生成器默认在邮件存储根目录的 `.snowflake` 子目录持久化时钟状态，可通过 `Snowflake:StateDirectory` 指定持久化路径。
