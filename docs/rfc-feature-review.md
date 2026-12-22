# 邮件服务器 RFC 功能对照

当前项目范围及测试入口见[邮件功能待办与一次性验收](mail-acceptance.md)。本页列出的独立日历、通讯录和 DAV 同步仅作历史对照，不纳入开发和验收。

基于提交 `4858fd8` 的源码、示例配置和测试用例静态审查。范围涵盖对外 SMTP 接收与中继、认证提交、本地投递、出站投递和 IMAP。未启动服务、运行测试或检查线上配置。表中“已有”表示找到了对应实现，“未见”指在本仓库的默认处理链中未找到，外部网关或自定义插件可能另有实现。

优先级按邮件误处理、投递可靠性和互操作风险排列。P0 建议先修，P1 建议近期补齐，P2 按业务选用。优先级是工程建议，与 RFC 的强制程度分别判断。

## 一、基础协议和投递可靠性

| 一级功能 | 二级功能 | 现状 | 功能描述与验收要点 | 依据 |
|---|---|---|---|---|
| SMTP 会话 | 基本命令与顺序 | 已有 | 支持 HELO、EHLO、MAIL、RCPT、DATA、RSET、NOOP、QUIT。会话内可重置事务，检查发件人、收件人顺序。 | [5321 §4.1](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.1) |
| SMTP 会话 | HELP 能力声明 | P1 不一致 | EHLO 末行宣告 HELP，命令分派却落入 502。可移除声明，或实现 HELP 并返回 214。 | [5321 §4.1.1.8](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.1.1.8) |
| SMTP 会话 | 地址验证与列表展开 | 已有策略 | VRFY 返回 252，EXPN 返回 502。无需为补齐功能公开用户清单。 | [5321 §3.5](https://www.rfc-editor.org/rfc/rfc5321.html#section-3.5) |
| SMTP 会话 | HELO 与扩展参数 | P1 部分 | MAIL 参数校验未见按普通 HELO 和 EHLO 区分。应测试 HELO 后提交 SIZE、BODY，以及重复问候后事务是否清空。 | [5321 §4.1.4](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.1.4) |
| SMTP 会话 | 流水线与增强状态码 | 已宣告，待测 | 已宣告 PIPELINING 和 ENHANCEDSTATUSCODES。用批量收件、部分拒绝、重置和下一事务验证回复顺序及状态码。 | [2920](https://www.rfc-editor.org/rfc/rfc2920.html) · [2034](https://www.rfc-editor.org/rfc/rfc2034.html) |
| 信封地址 | 空反向路径 | 已有 | 接受 MAIL FROM:<>，生成退信时使用空信封发件人，并跳过对空发件人的再次退信。 | [5321 §4.5.5](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.5.5) |
| 信封地址 | Postmaster 保留地址 | P1 缺失 | 通用解析要求 @，导致无域名的 RCPT TO:<Postmaster> 被拒。应支持大小写变体，并保证各接收域 postmaster 地址可投递到管理员邮箱。 | [5321 §4.5.1](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.5.1) |
| 信封地址 | 本地部分大小写 | P0 有误投风险 | 当前整地址转小写，收件人也按忽略大小写去重。外域 User 和 user 可能合并。应保留原始本地部分，域名可忽略大小写，本地域自行定义邮箱匹配规则。 | [5321 §2.4](https://www.rfc-editor.org/rfc/rfc5321.html#section-2.4) |
| 信封地址 | 引号与地址字面量 | 部分 | 入口支持引号、加号及 IP 字面量。需验证后续存储、分域、转发和出站发送能保留原地址语义。 | [5321 §4.1.3](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.1.3) |
| 邮件接收 | DATA 失败后的会话同步 | P0 有风险 | 超限或坏头部可在终止行前抛错，捕获后直接回到命令循环。应在受限时间和字节数内读完终止行后回复，无法同步时关闭连接。验收时确认剩余正文绝不会进入命令处理。 | [5321 §4.1.1.4](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.1.1.4) |
| 邮件接收 | 点号透明处理 | P1 部分 | 已识别单点终止及双点还原。对其他以点开头的非终止行也应移除首点。覆盖单点、双点、多点和点加文本。 | [5321 §4.5.2](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.5.2) |
| 邮件接收 | 大小与资源限制 | 已有 | SIZE 预检、DATA 实际字节计数、临时文件、头部大小、Received 跳数限制和收件人数上限均有实现。超出收件人数返回 452。 | [1870](https://www.rfc-editor.org/rfc/rfc1870.html) · [5321 §4.5.3](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.5.3) |
| 邮件接收 | 8 位正文 | 已有，待联测 | 接受 BODY=7BIT 和 BODY=8BITMIME，有原始字节保留测试。应验证向不支持 8BITMIME 的下一跳转发时的编码和签名。 | [6152](https://www.rfc-editor.org/rfc/rfc6152.html) |
| 投递追踪 | Received 逐跳记录 | P0 未见 | 目前看到了对已有 Received 的计数。每次 SMTP 接收后应在头部最前方添加本跳来源、接收主机和时间，保留旧记录顺序。 | [5321 §4.4](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.4) |
| 投递追踪 | Return-Path 最终投递 | P0 未见 | 本地最终投递时根据 SMTP 信封反向路径生成唯一的 Return-Path，空路径保留 <>。纯中继不应提前写入。测试同一封信同时本投、转发时的两个副本。 | [5321 §4.4](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.4) |
| 邮件提交 | 端口与身份认证 | 已有 | 示例配置区分 25 接收、465 隐式 TLS、587 STARTTLS。后两者要求认证，代码还检查发件地址授权并限制中继。 | [6409](https://www.rfc-editor.org/rfc/rfc6409.html) · [8314](https://www.rfc-editor.org/rfc/rfc8314.html) |
| 邮件提交 | AUTH 扩展信封参数 | P1 部分 | 已有 AUTH 登录机制，但宣告 AUTH 时 MAIL FROM 的合法 AUTH= 参数仍会被 555 拒绝。需按会话信任级别解析与处理，不能据此直接授予身份。 | [4954 §5](https://www.rfc-editor.org/rfc/rfc4954.html#section-5) |
| 邮件提交 | 邮件头规范化 | P1 待核验 | 已校验认证用户的发件头。应单独测试提交端对缺失 Date、Message-ID、无效 From 的补齐或拒绝策略，避免在普通中继阶段随意改写原文。 | [6409 §8](https://www.rfc-editor.org/rfc/rfc6409.html#section-8) · [5322 §3.6](https://www.rfc-editor.org/rfc/rfc5322.html#section-3.6) |
| 外发路由 | MX 选择与回退 | 已有 | 按优先级选 MX，同级随机，无 MX 时回退到域名。已识别 Null MX。建议补测混合普通 MX 和 Null MX 的异常配置。 | [5321 §5](https://www.rfc-editor.org/rfc/rfc5321.html#section-5) · [7505](https://www.rfc-editor.org/rfc/rfc7505.html) |
| 外发路由 | DNS 失败分类 | P1 部分 | 查询异常统一临时失败，空 MX 列表回退域名。需明确区分 NXDOMAIN、无 MX 记录、SERVFAIL 和超时，分别走永久失败、地址回退或重试。 | [5321 §5.1](https://www.rfc-editor.org/rfc/rfc5321.html#section-5.1) |
| 投递队列 | 重试与过期 | P1 默认窗口短 | 已有租约恢复、指数退避和随机抖动。默认 12 次尝试，连续临时失败且及时调度时约 18.8～22.2 小时耗尽。建议增加按入队时间控制的过期策略。RFC 通常建议至少 4～5 天，具体可配置。 | [5321 §4.5.4.1](https://www.rfc-editor.org/rfc/rfc5321.html#section-4.5.4.1) |
| 退信 | 失败通知 | 已有 | 永久失败、重试耗尽和配额超限有不同模板，包含队列号、收件人和原因。 | [5321 §6.1](https://www.rfc-editor.org/rfc/rfc5321.html#section-6.1) |
| 退信 | 机器可读 DSN | P1 未见 | 在可读说明外生成 multipart/report 和 message/delivery-status，逐收件人提供 Final-Recipient、Action、Status 以及适用的诊断信息。 | [3464](https://www.rfc-editor.org/rfc/rfc3464.html) |

## 二、邮件认证、可选扩展和邮箱访问

| 一级功能 | 二级功能 | 现状 | 功能描述与验收要点 | 依据 |
|---|---|---|---|---|
| 传输安全 | STARTTLS | 已有 | 支持升级 TLS，握手后重建会话状态，丢弃原问候及事务信息。 | [3207 §4](https://www.rfc-editor.org/rfc/rfc3207.html#section-4) |
| 传输安全 | MTA-STS、DANE、TLS-RPT | 已有代码，部署待验 | 直接投递路径包含策略获取、TLSA 检查和报告逻辑。实际效果取决于可信 DNSSEC 解析、证书与策略配置。 | [8461](https://www.rfc-editor.org/rfc/rfc8461.html) · [7672](https://www.rfc-editor.org/rfc/rfc7672.html) · [8460](https://www.rfc-editor.org/rfc/rfc8460.html) |
| 来信认证 | SPF | P1 未见 | 根据连接来源 IP、信封发件域或 HELO 身份计算校验结果。现有域名 DNS 诊断无法替代逐封验证。 | [7208](https://www.rfc-editor.org/rfc/rfc7208.html) |
| 来信认证 | DKIM 验签 | P1 部分 | 已有出站 RSA-SHA256 签名。入站看到签名头提取，未见通过 DNS 公钥验证头部签名及正文哈希。 | [6376](https://www.rfc-editor.org/rfc/rfc6376.html) |
| 来信认证 | DMARC 对齐与策略 | P1 未见 | 将可见 From 域与通过 SPF 或 DKIM 的域做对齐检查，结合发布策略和本地规则决定接收、隔离或拒绝。 | [9989](https://www.rfc-editor.org/rfc/rfc9989.html) |
| 来信认证 | Authentication-Results | P1 未见本机生成 | 区分外部传入头和本机验证结果，处理冒用本机标识的头部，由可信验证节点写入本次判定。 | [8601](https://www.rfc-editor.org/rfc/rfc8601.html) |
| 转发 | ARC 认证链 | P2 未见 | 已有 SRS 地址改写。需要跨转发节点传递认证结果时，可增加 ARC 验证和封签。ARC 属实验性规范。 | [8617](https://www.rfc-editor.org/rfc/rfc8617.html) |
| SMTP 扩展 | DSN 回执协商 | P2 未支持 | 入站未宣告 DSN。支持时应解析 MAIL 的 RET、ENVID 和 RCPT 的 NOTIFY、ORCPT，保存逐收件人成功、失败、延迟通知偏好。 | [3461](https://www.rfc-editor.org/rfc/rfc3461.html) |
| SMTP 扩展 | SMTPUTF8 国际化地址 | P2 明确拒绝 | 目前返回 555。需要中文邮箱本地部分时，应同步修改地址解析、存储、查找、外发协商和退信。普通中文主题、正文可通过 MIME 实现。 | [6531](https://www.rfc-editor.org/rfc/rfc6531.html) · [6532](https://www.rfc-editor.org/rfc/rfc6532.html) |
| SMTP 扩展 | CHUNKING 与 BINARYMIME | P2 未支持 | 入站仅见 DATA。可先实现按字节长度读取 BDAT 和 LAST，再决定是否支持二进制正文及下一跳兼容处理。 | [3030](https://www.rfc-editor.org/rfc/rfc3030.html) |
| SMTP 扩展 | REQUIRETLS | P2 未支持 | 允许发件人对单封邮件要求后续传输使用 TLS，约束应随队列和中继传递。 | [8689](https://www.rfc-editor.org/rfc/rfc8689.html) |
| 邮箱访问 | IMAP4rev1 与常用扩展 | 已有 | 宣告 UIDPLUS、MOVE、IDLE、NAMESPACE、ENABLE、UTF8=ACCEPT、SPECIAL-USE，已有 FETCH、SEARCH、APPEND 等测试用例。 | [3501](https://www.rfc-editor.org/rfc/rfc3501.html) |
| 邮箱访问 | IMAP4rev2 | P2 未宣告 | 项目测试明确避免提前宣告 rev2。需要支持时按 rev2 命令、响应、邮箱名和状态语义逐项验收。 | [9051](https://www.rfc-editor.org/rfc/rfc9051.html) |
| 邮箱访问 | CONDSTORE 与 QRESYNC | P2 未宣告 | 支持修改序号和断线增量同步，减少大邮箱客户端反复扫描。 | [7162](https://www.rfc-editor.org/rfc/rfc7162.html) |

## 三、会议邀请、日历与邮件协作

以下是可选协作能力。SMTP 和 IMAP 可以传递会议邮件，邀请卡片和参会操作通常由客户端或 Webmail 提供。只做邮件邀请与回复时，无需先部署 CalDAV。表中的界面和工作流程为产品建议。

| 一级功能 | 二级功能 | 现状 | 功能描述与验收要点 | 依据 |
|---|---|---|---|---|
| 会议邮件 | 邀请识别 | 部分实现 | 识别首个 text/calendar，读取 MIME 的 method 参数及正文 UID、SEQUENCE。补测只有正文 METHOD、折行、多事件及普通 .ics 附件的场景。 | [RFC 6047](https://www.rfc-editor.org/rfc/rfc6047.html) |
| 会议邮件 | 会议详情卡片 | 未见 | Webmail 展示主题、起止时间、地点、组织者、参会人、说明及会议链接，区分普通日历文件与需要回复的邀请。 | [RFC 5545](https://www.rfc-editor.org/rfc/rfc5545.html) |
| 会议邮件 | 创建与发送 | 未见 | 生成 VEVENT，以 REQUEST 邀请参会人，保持 MIME method 和日历 METHOD 一致，同时提供可读正文。 | [RFC 6047](https://www.rfc-editor.org/rfc/rfc6047.html) |
| 会议邮件 | 接受、暂定、拒绝 | 未见 | 参会人选择状态后以 REPLY 回复组织者，携带原事件 UID、参会人身份和 PARTSTAT。 | [RFC 5546](https://www.rfc-editor.org/rfc/rfc5546.html) |
| 会议邮件 | 回执汇总 | 未见 | 组织者按事件、实例和参会人更新回复，展示已接受、暂定、已拒绝和未回复名单。 | [RFC 5546](https://www.rfc-editor.org/rfc/rfc5546.html) |
| 会议邮件 | 改期与去重 | 未见 | 关联组织者、UID 和 RECURRENCE-ID，结合 SEQUENCE、DTSTAMP 判断更新顺序，防止重复入历或旧版本覆盖。 | [RFC 5546](https://www.rfc-editor.org/rfc/rfc5546.html) |
| 会议邮件 | 取消会议 | 未见 | 处理 CANCEL，区分整组取消和单次取消，并同步撤销相应提醒。 | [RFC 5546](https://www.rfc-editor.org/rfc/rfc5546.html) |
| 会议邮件 | 邀请身份核验 | 未见 | 核验发件人与组织者、参会人或受托人的关系。未经核验的改期或取消请求不得自动覆盖已有日程。 | [RFC 6047](https://www.rfc-editor.org/rfc/rfc6047.html) |
| 会议邮件 | 建议新时间 | 未见 | 支持参会人提出 COUNTER，组织者可发更新邀请或 DECLINECOUNTER。 | [RFC 5546](https://www.rfc-editor.org/rfc/rfc5546.html) |
| 日历管理 | 导入与导出 | 未见 | 导入和导出 .ics 文件，支持无需回复的日程发布，避免把导入操作当作参会确认。 | [RFC 5545](https://www.rfc-editor.org/rfc/rfc5545.html) |
| 日历管理 | 时区与全天事件 | 未见 | 处理 UTC、TZID、VTIMEZONE、浮动时间及全天日期，正确解释结束日期不包含当天的语义。 | [RFC 5545](https://www.rfc-editor.org/rfc/rfc5545.html) |
| 日历管理 | 周期会议 | 未见 | 处理 RRULE、RDATE、EXDATE 与 RECURRENCE-ID，支持例外日期和单次改期。 | [RFC 5545](https://www.rfc-editor.org/rfc/rfc5545.html) |
| 日历管理 | 日程提醒 | 未见 | 解析 VALARM，按用户偏好启用提醒，对外部邀请携带的提醒操作进行限制。 | [RFC 5545](https://www.rfc-editor.org/rfc/rfc5545.html) |
| 日历管理 | 忙闲与冲突 | 未见 | 按授权查询 VFREEBUSY，提示日程冲突，同时隐藏无权查看的会议详情。 | [RFC 5546](https://www.rfc-editor.org/rfc/rfc5546.html) |
| 日历管理 | 任务与待办 | 未见 | 使用 VTODO 表达截止时间、优先级、进度与完成状态。 | [RFC 5545](https://www.rfc-editor.org/rfc/rfc5545.html) |
| 日历同步 | CalDAV | 未见 | 提供日历集合、查询和事件读写，供手机及桌面客户端同步。 | [RFC 4791](https://www.rfc-editor.org/rfc/rfc4791.html) |
| 日历同步 | 服务端调度 | 未见 | 通过 CalDAV 调度收件箱和发件箱处理邀请、回复和忙闲请求，避免与邮件重复发送。 | [RFC 6638](https://www.rfc-editor.org/rfc/rfc6638.html) |
| 通讯录 | vCard 电子名片 | 未见 | 识别和预览 .vcf 文件，支持导入、导出联系人。 | [RFC 6350](https://www.rfc-editor.org/rfc/rfc6350.html) |
| 通讯录 | CardDAV | 未见 | 让授权客户端查询、更新和同步通讯录。 | [RFC 6352](https://www.rfc-editor.org/rfc/rfc6352.html) |
| 邮件协作 | 阅读回执 MDN | 未见 | 识别回执请求，由用户授权后发送处理状态。与 SMTP 投递回执分开，不能据此证明本人读过正文。 | [RFC 8098](https://www.rfc-editor.org/rfc/rfc8098.html) |
| 邮件协作 | 休假自动回复 | 未见 | 按时间段和发件人限制重复回复，避免对邮件列表及自动通知反复响应。 | [RFC 5230](https://www.rfc-editor.org/rfc/rfc5230.html) |
| 邮件协作 | 一键退订 | 部分实现 | 已提取 List-Unsubscribe 和 List-Unsubscribe-Post。补充签名校验、用户确认及合规的 HTTPS POST 处理。 | [RFC 8058](https://www.rfc-editor.org/rfc/rfc8058.html) |
| 邮件规则 | Sieve 过滤 | 未见标准接口 | 已有自定义规则，可另行支持标准脚本对邮件进行分类、保存和转发。 | [RFC 5228](https://www.rfc-editor.org/rfc/rfc5228.html) |
| 邮件规则 | ManageSieve | 未见 | 供授权客户端上传、检查、启用和切换服务端过滤脚本。 | [RFC 5804](https://www.rfc-editor.org/rfc/rfc5804.html) |

现有依据见 [日历摘要解析](../src/MailServer.Infrastructure/Security/MimeInspectionService.cs)、[CalendarInviteInfo 数据结构](../src/MailServer.Domain/Abstractions.cs) 和 [IMAP 日历 MIME 结构测试](../tests/MailServer.Tests/ProtocolAndPluginTests.cs)。该测试检查邮件结构，未覆盖邀请回复和日程变更。

建议先用两个测试邮箱完成一次邀请、接受、改期、取消，再验证重复邮件、旧版邀请、单次例外和跨时区显示。

## 四、代码定位

| 核查范围 | 代码与测试 |
|---|---|
| SMTP 命令、能力、地址、DATA | [SmtpServer.cs](../src/MailServer.Smtp/SmtpServer.cs) 的命令循环、HandleMailFromAsync、ReplyCapabilitiesAsync、TryParsePathAndParameters、ReadDataAsync 和 [协议测试](../tests/MailServer.Tests/ProtocolAndPluginTests.cs) |
| 入站持久化和转发 | [InboundMessageService.cs](../src/MailServer.Infrastructure/MailFlow/Inbound/InboundMessageService.cs) 和 [MimeInspectionService.cs](../src/MailServer.Infrastructure/Security/MimeInspectionService.cs) |
| 出站路由、签名和安全策略 | [OutboundTransports.cs](../src/MailServer.Infrastructure/MailFlow/Outbound/OutboundTransports.cs)、[TransportSecurity.cs](../src/MailServer.Infrastructure/MailFlow/Outbound/TransportSecurity.cs) 和 [直投测试](../tests/MailServer.Tests/DirectMxAcceptanceTests.cs) |
| 队列和退信 | [DeliveryQueue.cs](../src/MailServer.Infrastructure/MailFlow/Outbound/DeliveryQueue.cs)、[DeliveryNotificationService.cs](../src/MailServer.Infrastructure/MailFlow/Outbound/DeliveryNotificationService.cs) 和 [示例配置](../mailserver.example.json) |
| 邮箱访问 | [ImapServer.cs](../src/MailServer.Imap/ImapServer.cs) 的 BaseCapabilities 与命令分派 |
