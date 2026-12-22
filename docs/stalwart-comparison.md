# Stalwart 与 MailServer 功能对比

核对日期为 2026-12-11。按邮件服务器语境，将“stalw”理解为 [stalwartlabs/stalwart](https://github.com/stalwartlabs/stalwart)。MailServer 依据当前工作区源码、配置和文档，Git HEAD 为 `4858fd8`。Stalwart 依据官方产品文档，涉及 Exchange 的功能从 1.2.0 起提供。表中“企业版”指官方明确列入商业订阅的功能，“未见”指在对应一侧所查资料中未找到同等实现。本次为静态功能核对，未进行互操作、反垃圾命中率或吞吐量测试。

## 1. 邮件协议与客户端

| 二级功能 | Stalwart | 本项目 MailServer |
|---|---|---|
| SMTP 收信与认证提交 | 接收服务器间邮件，也供客户端提交外发邮件 | 两种场景均支持，可分设监听端口和认证策略，支持 PIPELINING、SIZE、8BITMIME 和增强状态码 |
| IMAP 访问与同步 | 支持 IMAP4rev1、rev2，以及 ACL、CONDSTORE、QRESYNC 等扩展 | 服务端声明 rev1、UIDPLUS、MOVE、IDLE、NAMESPACE、ENABLE、UTF8=ACCEPT、SPECIAL-USE。可实时等待新邮件，未声明 rev2 和快速重同步 |
| POP3 下载 | 提供 POP3、STLS 和 SASL | 未见 POP3 监听服务 |
| JMAP 邮件接口 | 提供标准化邮箱、邮件、搜索、共享和配额接口，支持 WebSocket | Webmail 使用项目自有 gRPC 契约，第三方 JMAP 客户端缺少对应入口 |
| Exchange 客户端接入 | 社区版支持 MAPI over HTTP、EWS、ActiveSync 和 Autodiscover，需启用。经典 Outlook 可用 Exchange 账户接入 | 可按 SMTP/IMAP 配置兼容客户端。未见 Exchange 协议端点 |
| 浏览器邮箱 | 可接入 JMAP Webmail，如 Bulwark，也可托管 Web 应用 | 同仓提供独立 Vue Webmail 网关，支持读信、搜索、下载附件、更新邮件和提交发信。跨机网关支持 mTLS |

依据：[Stalwart 协议清单](https://github.com/stalwartlabs/stalwart)、[Exchange 发布说明](https://www.stalw.art/blog/microsoft-exchange-replacement/)、[Web 应用托管](https://stalw.art/docs/management/applications/)、[Bulwark](https://github.com/bulwarkmail/webmail)、[本项目 IMAP 能力声明](../src/MailServer.Imap/ImapServer.cs)、[SMTP 实现](../src/MailServer.Smtp/SmtpServer.cs)、[Webmail 接口契约](../src/MailServer.Api/Protos/webmail.proto)。

## 2. 团队协作

| 二级功能 | Stalwart | 本项目 MailServer |
|---|---|---|
| 共享日历与会议 | CalDAV 日历与调度，支持跨客户端同步事件和处理邀请 | 未见日历集合、会议调度或 CalDAV 服务 |
| 联系人同步 | CardDAV 地址簿，可供桌面和移动设备同步 | 有邮箱账号目录，未见用户地址簿或 CardDAV 同步入口 |
| 用户文件空间 | WebDAV 文件服务，用户可以独立管理文件 | 可存储邮件原文、下载附件，未见面向用户的 WebDAV 文件空间 |
| 共享邮箱 | 群组成员可访问同一份邮件、日历和联系人，并以群组身份发信 | 有收件别名、邮箱账号和发件授权，未确认共享文件夹 ACL 或同等群组邮箱 |
| 移动端协作 | ActiveSync 可在一个企业账户中同步邮件、日历、联系人和任务 | 移动浏览器可使用 Webmail，也可通过支持 IMAP 的客户端收信，未见跨类型同步 |

依据：[Stalwart 服务总览](https://stalw.art/docs/)、[Exchange 数据共享与群组邮箱](https://stalw.art/docs/email/exchange/)、[本项目 Webmail](../webmail_src/README.md)、[账号目录接口](../src/MailServer.Api/AccountDirectoryEndpoints.cs)。

## 3. 路由、队列与投递

| 二级功能 | Stalwart | 本项目 MailServer |
|---|---|---|
| MX 直投与中继 | 按策略选择目标 MX 或上游中继 | 默认直投 MX，可回退 A/AAAA、切换 MX/IP。可配对独立公网中继，由主服务器主动连接，DKIM 私钥留在主服务器 |
| 持久化队列 | 接收后落入共享队列，集群投递节点可接手处理 | 业务库存储队列，独立 Worker 执行外投，多机共享 MySQL 并通过租约协调任务 |
| 重试与退信 | 按收件人记录结果，临时失败重试，永久失败或过期后结束并按策略通知 | 支持重试和退信，后台可按收件人区分本地副本、隔离、远端结果、下次重试 |
| 传输安全 | 支持 STARTTLS、MTA-STS、DANE 和 TLS-RPT | 直投链路也支持这四项，托管域可发布 MTA-STS 策略 |
| 域名投递验收 | 提供 DNS 配置与投递诊断，所查资料未确认同样的回信关联流程 | 后台发送探测邮件，展示所选路由、TLS 和远端响应，再关联回信确认入站 |

依据：[Stalwart MTA](https://stalw.art/docs/mta/)、[投递队列](https://stalw.art/docs/mta/outbound/queue/)、[传输策略](https://www.stalw.art/docs/mta/outbound/tls/)、[本项目投递配置](configuration.md)、[域名探测接口](../src/MailServer.Api/DomainProbeEndpoints.cs)、[分机部署](distributed-deployment.md)。

## 4. 域名认证、内容安全与反滥用

| 二级功能 | Stalwart | 本项目 MailServer |
|---|---|---|
| 外发域身份 | 支持 DKIM 签名，生成域名所需的 DNS 记录 | 可生成 RSA 2048 DKIM 密钥、签署外发邮件、生成 SPF/DMARC 记录，并对照期望值检查实际 DNS |
| 入站身份验证 | 内建 SPF、DKIM、DMARC、ARC，过滤器可使用验证结果 | 已确认 DNS 配置、外发签名和 MIME 检查，未确认同等的入站四项验证及策略执行链 |
| 垃圾邮件与钓鱼 | 综合 DNS 黑名单、链接、邮件结构、规则评分和统计分类器，可更新规则。AI 分类属企业版 | 有灰名单、MIME/8BITMIME 安全插件、域规则和隔离。未见同等的统计训练、钓鱼情报订阅和综合评分 |
| 连接与登录保护 | 支持速率限制和自动封禁 | 分别限制入站 SMTP、认证 SMTP、IMAP 的每 IP 连接频率、并发数及登录失败次数。计数按进程保存 |
| 证书生命周期 | 支持通过 ACME 自动申请和续期 | 支持上传 PEM 或引用证书路径，检查私钥、用途、有效期和 SAN，按 SNI 选证书。未见内建 ACME 续期 |
| 邮箱静态加密 | 用户可登记 OpenPGP 或 S/MIME 公钥，由服务端在存储前加密，正文搜索随之受限 | 已确认传输加密和证书管理，未见按用户公钥自动加密入库邮件的实现 |

依据：[Stalwart 反垃圾处理流程](https://stalw.art/docs/spamfilter/)、[DNS 记录](https://stalw.art/docs/install/dns/)、[静态加密](https://www.stalw.art/docs/encryption/at-rest/)、[安装与 ACME](https://www.stalw.art/docs/install/)、[本项目安全配置](configuration.md)、[系统插件](plugins.md)、[MIME 检查](../src/MailServer.Infrastructure/Security/MimeInspectionService.cs)。

## 5. 身份、域名与授权

| 二级功能 | Stalwart | 本项目 MailServer |
|---|---|---|
| 多域与地址映射 | 托管多域，支持域别名、邮箱别名、邮件列表、子地址和 catch-all | 支持多域、域内邮箱和收件别名。邮件列表、子地址和 catch-all 的同等语义未确认 |
| 身份目录 | 可使用内部目录、LDAP、SQL 或 OpenID Connect 身份源 | 使用项目自己的邮箱账号认证，SMTP 提供 AUTH PLAIN/LOGIN，SDK 提供认证扩展点。未见随附 LDAP/OIDC 连接器 |
| 账号配置与同步 | 企业版提供 SCIM，可由组织身份平台自动配置账号；按域选目录也属企业版 | 管理后台和 API 维护域及账号，未见 SCIM 端点 |
| 邮箱容量 | 支持用户磁盘配额，并可通过标准协议暴露配额 | 有邮箱配额处理和失败回归测试，IMAP 能力列表未声明 QUOTA |
| 租户委派与品牌 | 企业版可分配租户管理员、域和配额，并定制租户或域品牌 | 支持多域和后台操作权限，未确认有独立的租户管理边界、租户配额及品牌继承 |

依据：[Stalwart 版本对照](https://www.stalw.art/compare/)、[目录接入](https://www.stalw.art/docs/install/)、[企业版功能边界](https://stalw.art/docs/server/enterprise/)、[本项目账号认证](../src/MailServer.Infrastructure/Accounts/AccountAuthenticator.cs)、[别名测试](../tests/MailServer.Tests/MailRulesAndAliasesTests.cs)、[配额测试](../tests/MailServer.Tests/QuotaFailureTests.cs)。

## 6. 规则、搜索与扩展

| 二级功能 | Stalwart | 本项目 MailServer |
|---|---|---|
| 用户邮件规则 | 支持 Sieve 脚本，客户端可经 ManageSieve 或 JMAP 管理 | 后台维护域级邮件规则。未见用户 Sieve 解释器或 ManageSieve 端点 |
| 规则验证 | 支持可编程 Sieve 过滤，所查资料未核实与本项目相同的草稿对照方式 | 管理员可选最近一封邮件或指定邮件 ID，对比已保存规则与草稿的逐项命中及拟执行动作 |
| 外部处理与插件 | 支持 Sieve、Milter、MTA Hooks，可在 SMTP 处理阶段接入外部服务 | .NET SDK 可介入连接、认证、收发件人、内容、接收决策、出站投递、IMAP 命令和审计。后台可启停、调序和改参数 |
| 邮件搜索 | 提供 IMAP/JMAP 邮件搜索，存储层区分搜索索引与邮件原文 | IMAP 与 Webmail 提供检索。Worker 为新旧邮件补建预解析数据，缺失或不完整时回读原文 |

依据：[Stalwart 邮件过滤与外部集成](https://stalw.art/docs/mta/filter/)、[存储分工](https://stalw.art/docs/storage/)、[本项目插件扩展点](plugins.md)、[邮件规则试运行](../README.md)、[检索补建](configuration.md)。

## 7. 存储、部署与扩展容量

| 二级功能 | Stalwart | 本项目 MailServer |
|---|---|---|
| 元数据后端 | 默认嵌入式 RocksDB，另支持 FoundationDB、PostgreSQL、MySQL、SQLite 等 | 使用 SQLite 或 MySQL，各有独立迁移。SQLite 定位单机、单投递 Worker |
| 原文与附件 | Blob 存储可独立配置，支持 S3 兼容服务及 Azure 对象存储 | 元数据与原文分开，原文可用本地目录、共享挂载或 S3 兼容存储，支持 S3 本地缓存限制 |
| 多节点协调 | 节点共享存储，可经 Kafka、NATS 或 Redis 协调 | SMTP、IMAP、API、Worker 可分机运行，共用 MySQL 和原文存储，使用节点心跳、任务租约和资源预算 |
| 分片、读副本 | 企业版支持 Blob 等存储分片，以及 PostgreSQL/MySQL 只读副本 | 未见同等的内建分片或业务读副本路由 |
| 部署形态 | Rust 服务端，可单机或集群部署，支持 Linux、Windows 和 Docker | .NET 10，可由 CLI 合并或拆分服务，提供 Windows 启动脚本、便携单文件及 Docker Compose |
| 资源调节 | 可调队列工作线程和流量处理参数 | 后台提供 512 MB 至 32 GB 的七个环境预设，可热调缓存预算、连接和投递并发。档位表示目标环境，不能据此推算吞吐 |

依据：[Stalwart 安装与集群](https://www.stalw.art/docs/install/)、[队列调优](https://www.stalw.art/docs/performance/mail-throughput/)、[企业版存储特性](https://stalw.art/docs/server/enterprise/)、[本项目部署](deployment.md)、[多机协调](distributed-deployment.md)、[资源档位](configuration.md)。

## 8. 管理、可观测性与开发验收

| 二级功能 | Stalwart | 本项目 MailServer |
|---|---|---|
| 管理入口 | Web 管理台、管理接口和 CLI | Vue 管理台、版本化 HTTP API、Swagger、CLI；后台操作按权限控制 |
| 日志与遥测 | 支持 OpenTelemetry 等日志和跟踪输出；内建历史指标、实时遥测面板与告警属企业版 | 有本机 SQLite 日志、文本日志、性能诊断、资源状态及历史查询。远端响应的可见范围取决于节点日志保留 |
| 已删除数据恢复 | 企业版支持恢复已删除项目和账号 | 未确认同等的账号及已删除项目恢复流程 |
| 收件人投递追踪 | 队列可查各收件人结果，历史投递追踪涉及企业版功能 | 同一封邮件可按地址查看本地投递、隔离或外投结果，结合远端应答和下次重试时间排查 |
| CI 临时测试收件箱 | 所查官方资料未确认同等的临时地址分配与等待接口 | CI 可通过 API 申请带有效期的地址，向回环 SMTP 端口投信，长轮询断言正文和附件名。默认关闭，数据存于进程内 |

依据：[Stalwart 版本对照](https://www.stalw.art/compare/)、[队列语义](https://stalw.art/docs/mta/outbound/queue/)、[企业版遥测与恢复](https://stalw.art/docs/server/enterprise/)、[本项目管理工作流](../README.md)、[日志与节点边界](local-logs-and-snowflake-ids.md)、[CI 收件箱配置](configuration.md)。
