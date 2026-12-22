# MailServer 邮件与团队协作验收目标

首期面向 Webmail 和 Thunderbird。按用户要求，使用本地自动化协议会话和 Webmail 服务测试验证客户端场景。管理员、共享邮箱成员甲与乙、无权限成员丙分别使用自己的账号。

| 能力 | 端到端验收 |
|---|---|
| IMAP4rev2 | 按 RFC 9051 核对协议语法、状态转换、能力协商、邮箱列表、搜索与结果引用、字面量和消息读写。用本地协议客户端测试 rev1 和 rev2 两种模式，覆盖断线重连、增量同步和两个客户端并发修改。完成后才宣告 IMAP4rev2。 |
| 共享 support@ | 甲用 Thunderbird、乙用 Webmail，以各自身份打开同一邮箱。甲处理一封邮件后乙看到更新，乙能以 support@ 回复，收件人看到该地址；成员能查到发出的回复，管理员能追踪实际操作者。交换客户端再次验证。丙和已被撤权的成员不能再读信、下载附件或以该地址发信。 |
| 共享日历与邀请 | Thunderbird 通过 CalDAV、Webmail 通过日历界面操作同一个团队日历。覆盖创建、更新、取消、参会人回应、只读成员和撤权；通过邀请标识关联更新，避免生成重复会议。验证跨时区事件与重复会议的单次变更。 |
| 团队通讯录 | Thunderbird 通过 CardDAV、Webmail 通过通讯录界面读写同一团队地址簿。覆盖新建、查找、编辑、删除、重连后同步、只读授权、并发编辑冲突和撤权。 |
| 邮件安全与反滥用 | 以固定版本 Stalwart 社区版源码为参照。分别验证入站身份、内容与链接分析、规则评分、连接与认证防护以及外发滥用限制。记录输入、预期处置、实际 SMTP 回复、投递去向和管理员可见原因。 |

## 共享邮箱的成员配置

共享地址使用本域独立邮箱账号，例如 `support@example.com`。管理员在 `/api/v1/domains/{domainId}/accounts/{sharedAccountId}/members` 查询成员；向其子路径 `/{memberAccountId}` 发起 PUT 可添加成员，DELETE 可撤权。查询需要域账号读取权限，变更需要域账号管理权限。SQLite 与 MySQL 均有 `SharedMailboxMembers` 迁移，升级实例需运行项目的数据库迁移。

成员使用个人邮箱登录。Webmail 列出共享文件夹，并在写信时提供发件地址选择。从共享邮箱回复默认选用该邮箱地址。SMTP 客户端可将共享地址配置为发件身份。服务端记录实际认证账号，并为共享邮箱安排已发送副本。

IMAP 通过共享命名空间列出文件夹，例如 `#shared/support@example.com/INBOX`。成员可订阅或取消订阅，可读信、修改标记以及在同一共享账号内移动邮件。撤权后，已选中共享文件夹的会话会在下次访问时关闭该选择，IDLE 在刷新时重新检查成员关系。已下载到设备的副本保留在设备上。

## 安全实现的对照基线

上游固定为 [Stalwart v1.2.4](https://github.com/stalwartlabs/stalwart/tree/efe45e298babd96a7c20118bdb465990ff73a754)。本地参考副本为仓库根目录下的 `.cache/stalwart-v1.2.4`。

| 上游源码入口 | 对本项目的实现与验收要求 |
|---|---|
| [SMTP MAIL](https://github.com/stalwartlabs/stalwart/blob/v1.2.4/crates/smtp/src/inbound/mail.rs) | SPF 输入取自连接与信封。覆盖普通 MAIL FROM、空反向路径、DNS 临时失败和同一连接多封邮件的状态重置。 |
| [SMTP DATA](https://github.com/stalwartlabs/stalwart/blob/v1.2.4/crates/smtp/src/inbound/data.rs) | 接收完整原文后验证 DKIM、ARC，并结合信封身份、签名结果和 From 域计算 DMARC 对齐。覆盖签名通过、正文被改动、合法转发、不可信的来信自带认证头，以及临时错误。 |
| [分类评分](https://github.com/stalwartlabs/stalwart/blob/v1.2.4/crates/spam-filter/src/analysis/score.rs) | 对照标签、规则权重、分类器及处置条件，用固定样本核对正常邮件、疑似钓鱼、高风险垃圾邮件的命中理由与最终动作。企业版 AI 分支单列。 |
| [DNS 黑名单模块](https://github.com/stalwartlabs/stalwart/blob/v1.2.4/crates/spam-filter/src/modules/dnsbl.rs) 与 [链接分析](https://github.com/stalwartlabs/stalwart/blob/v1.2.4/crates/spam-filter/src/analysis/url.rs) | 通过受控 DNS 和本地邮件样本验证信誉及链接信号。记录查询失败、超时与规则未命中的区别。 |

双端验收需分别记录客户端版本与实测结果。上游可配置的拒收、丢弃等动作须核对发行配置和场景；将“支持某动作”和“默认启用某动作”分别记录。
