# 官方 Webmail 接入说明

服务端沿用 [mailserver.webmail.v1.Webmail](../src/MailServer.Api/Protos/webmail.proto) 和现有的 Bearer 会话。账号由服务端从凭据确定。客户端使用现有的 gRPC 生成步骤即可获得新增方法。浏览器调用 HTTPS 网关的 `/api/webmail/actions/{operation}`，变更操作使用 POST，携带会话 Cookie 和 `X-Webmail-CSRF`。64 位 ID 在浏览器中使用十进制字符串。

## 写信和整理

| 网关操作 | 服务方法 | 行为 |
|---|---|---|
| send | SubmitMail | mode 取 new、reply、all、forward。提交 text 和由编辑器生成的 html。相同发送操作重试使用同一 requestId。draft 表示仅保存，draftId 表示正在编辑的旧草稿。 |
| change | UpdateMail | star、unstar、seen、unseen、archive、trash、move。move 传当前账号的目标 folderId。 |
| folder | CreateFolder | 在登录账号内创建文件夹。 |

回复或转发使用 source 指定当前账号原件。官方富文本编辑器将原信插入正文，提交时将 quote 设为 false，避免二次引用。服务端回复时设置 In-Reply-To 和 References。普通附件通过 files 上传，转发和编辑草稿可用 keepAttachments 保留所选附件。服务器仅接受允许的标签、格式和内嵌图片，移除远程图片、脚本与其他属性。密送地址只存入草稿或投递信封。

## 读取邮件

`GetMessage` 增加可选的 `invitation`、`contacts`、`receipt_requested`、`has_unsubscribe` 字段。所有来信字段均作为不可信文本显示，禁止直接拼接 HTML。原始附件仍走 `DownloadAttachment`。

- 每封邮件预览首个可解析的单事件日历，支持内嵌 text/calendar 和 .ics。日期使用 yyyy-MM-dd，结束日期不包含当天。带时区时间转换为 UTC 并提供 time_zone。浮动时间保持无时区形式。
- vCard 预览支持 UTF-8、折行、FN、TEL 和 EMAIL。异常附件或超过单项 256 KiB 预览预算的内容不必阻止邮件阅读。预览最多扫描 128 个 MIME 部件、共 1 MiB。
- 预览邮件不会触发阅读回执、退订或参会操作。收到邀请时先查询 GetMeeting，只有服务端存在可信状态且当前账号被邀请时才显示可执行操作。外部会议可阅读、下载，在其他邮件客户端处理。

## 会议邮件

| gRPC 方法 | 调用约定 | 客户端处理 |
|---|---|---|
| SaveMeeting | 新建时传新的 request_id UUID，uid 留空。更新时传原 uid、当前 expected_sequence 和新的 request_id | 同一操作重试复用 UUID。记录响应的 key 和 sequence。更新时沿用参会人名单。 |
| GetMeeting | 传 uid 和 organizer | 仅组织者和名单内账号可查。用返回的 attendees、instance_replies 和 cancelled_instances 刷新状态。 |
| ReplyMeeting | 传 key、sequence 和 ACCEPTED、TENTATIVE 或 DECLINED。可指定 recurrence_id | 只允许当前参会人回复。重复选择当前状态不再发信。 |
| CancelMeeting | 传 uid、expected_sequence。单次取消传原始实例开始时间 recurrence_id，整组取消留空 | 仅组织者可操作。收到 Aborted 时重新加载，不能用旧版本直接覆盖。 |

新建示例使用 protobuf JSON 字段名。实际传输沿用 gRPC。

```json
{
  "requestId": "7cb0ad8f-e9b9-433a-889e-b6ad4399bb42",
  "title": "周会",
  "location": "会议室 1",
  "start": "2026-12-21T02:00:00Z",
  "end": "2026-12-21T03:00:00Z",
  "attendees": ["alice@example.test", "bob@example.test"],
  "recurrenceRule": "FREQ=WEEKLY;COUNT=3"
}
```

创建接口接受 UTC 整秒时间或全天日期。重复规则支持 DAILY、WEEKLY、MONTHLY、YEARLY，可依次指定 INTERVAL 和 COUNT。按完整邮件地址匹配参会人，请使用账号主地址。整个 gRPC 入站请求仍受 16 KiB 限制。通过已认证 SMTP 提交的 REPLY 仅在信封、From、实际账号、参会身份、组织者和序列号均匹配时更新本机会议。未认证来信不能修改可信会议记录。

## 用户设置与确认操作

| 方法 | 行为 |
|---|---|
| GetMailPreferences / SaveMailPreferences | 读取、整份保存当前账号的收信规则和休假设置。保存时原样回传 revision，版本过期时刷新后重试。清空 vacation_text 关闭自动回复。启用时传起止时间和 1 至 90 天间隔，0 表示默认 7 天。 |
| SendReadReceipt | 传邮箱副本 message_id 和 confirm。明确拒绝传 false，同一账号对同一原始 Message-ID 只处理一次。目标必须与原信封发件人一致。 |
| Unsubscribe | 用户明确确认后传 message_id 和 confirm=true。服务端从原件提取地址并重新验签，客户端不能提交任意 URL。未发出请求返回 sent=false。 |

退订要求同一份通过验证的 DKIM 签名覆盖两个退订头，签名域等于发件域，目标为单个 HTTPS 域名地址、443 端口、可用公网 IPv4，不跟随重定向。调用失败后会保留短时防重记录。外部 HTTP 与本地提交无法构成原子事务，发生超时请先提示用户结果未确定。

收信规则存放在 settings-get 和 settings-save 的 rules 数组中。按顺序检查已启用的规则，命中第一条后停止。同一条中的多个值满足任一即可。支持 From、To、Cc 和 Subject 字段，比较方式为 contains 或 is，忽略大小写。域级移动规则优先，目的文件夹不存在时保留在收件箱。

```json
{"rules":[{"name":"周报","enabled":true,"field":"Subject","op":"contains","values":["项目周报","每周进展"],"folder":"Archives"}]}
```

升级时同步更新 API 和网关。读取旧设置时自动转换旧版表单生成的规则，下一次保存时写入新格式。手写过滤内容不再执行，原文保留在服务器，hasLegacyBackup 为真时页面提示用户复核。旧协议的字段编号 1 已保留，不再接收脚本。

## 部署与验证边界

升级时使用项目现有数据库迁移流程应用 MailInteractions。SQLite 和 MySQL 均新增 mail_interactions 表以及两处可空 DsnOptions 列。由同一个 Worker 处理投递通知和休假回信。升级前备份数据库，代码构建或测试不替代部署迁移。

- SMTP 对外公布的 SIZE 上限取 `Smtp:MaximumMessageBytes` 和 `Storage:MaximumMessageBytes` 减去 2048 字节后的较小值。预留空间用于本机写入追踪头和认证结果。示例保持 50 MiB 的 SMTP 收信上限。
- `Smtp:PostmasterAddress` 指向已配置的本地账号或别名。留空使用 postmaster@服务器主机名。各托管域仍需配置 postmaster 账号或别名。
- `Smtp:VerifyInboundAuthentication` 在示例配置开启，已有未配置实例默认关闭。开启后对未认证 SMTP 来信计算 SPF、DKIM 与严格同域 DMARC 结果，写入 Authentication-Results。当前仅记录结果，不自动拒收或隔离。未提供 SPF 宏、全部 CIDR 变体、DMARC 父域策略发现和宽松组织域对齐。
- `Delivery:RetryLifetimeHours` 在示例中设为 120。正值优先于 MaximumAttempts，最大 8760 小时。留空或 0 沿用原有次数上限。认证提交端口支持 RET、ENVID、NOTIFY、ORCPT，本机向下一跳交付成功时报告 relayed，不代表收件人已阅读。首次暂时失败按请求生成延迟通知。
- [统一回归](mail-acceptance.md)覆盖服务端、协议契约和本地双账号浏览器流程。使用隔离的演示邮箱，未向公网发送测试信或真实退订请求。
