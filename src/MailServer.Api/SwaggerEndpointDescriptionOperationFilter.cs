using System.Text.RegularExpressions;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace MailServer.Api;

public sealed class SwaggerEndpointDescriptionOperationFilter : IOperationFilter
{
    private static readonly IReadOnlyDictionary<string, OperationText> Descriptions =
        new Dictionary<string, OperationText>(StringComparer.OrdinalIgnoreCase)
        {
            ["GET /api/v1/session/csrf"] = new(
                "获取会话 CSRF 令牌",
                "返回令牌和请求头名称，并设置配套 Cookie。使用后台会话登录或修改数据时，需一并提交。"),

            ["POST /api/v1/session/login"] = new(
                "登录后台会话",
                "校验 CSRF 令牌和管理员凭据，签发后台会话 Cookie。"),

            ["GET /api/v1/session/me"] = new(
                "获取当前登录身份",
                "返回当前认证身份的标识、用户名和认证状态。"),

            ["GET /api/v1/session/permissions"] = new(
                "获取当前权限",
                "返回系统权限、适用于所有域的权限，以及逐域授权。"),

            ["POST /api/v1/session/logout"] = new(
                "退出后台会话",
                "校验 CSRF 令牌并清除后台会话 Cookie。"),

            ["GET /api/v1/health/live"] = new(
                "检查进程存活",
                "确认 API 进程能处理 HTTP 请求。"),

            ["GET /api/v1/health/ready"] = new(
                "检查服务就绪",
                "检查服务是否已具备处理请求的条件，未就绪时返回 503。"),

            ["GET /api/v1/overview"] = new(
                "获取系统概览",
                "返回域、账号、别名、存储、投递和 Direct MX 就绪性汇总。"),

            ["GET /api/v1/system/info"] = new(
                "获取服务器和系统信息",
                "返回主机名、系统架构、运行时、部署模式和服务启动时间。"),

            ["GET /api/v1/monitor"] = new(
                "获取资源监控历史",
                "按小时范围返回 CPU、内存、磁盘和网络的历史采样。"),

            ["GET /api/v1/overview/traffic"] = new(
                "获取邮件流量趋势",
                "按最近 24 小时或 7 天汇总邮件入库和投递尝试，并返回成功投递的 P95 耗时。"),

            ["GET /api/v1/tasks"] = new(
                "列出计划任务",
                "返回任务配置、运行状态及上次和下次执行时间。"),

            ["GET /api/v1/tasks/executions"] = new(
                "获取最近任务执行记录",
                "按开始时间倒序返回最近的任务执行记录，数量由 take 控制。"),

            ["GET /api/v1/tasks/executions/search"] = new(
                "分页查询任务执行记录",
                "按任务、状态和开始时间范围筛选，返回分页记录和总数。"),

            ["GET /api/v1/tasks/executions/{id}"] = new(
                "获取任务执行详情",
                "按执行记录 ID 返回状态、处理数量、时间和错误信息。"),

            ["PUT /api/v1/tasks/{id}"] = new(
                "更新计划任务配置",
                "设置自动调度、执行间隔、超时和批量大小。运行中时返回冲突。"),

            ["POST /api/v1/tasks/{id}/run"] = new(
                "手动执行计划任务",
                "触发指定任务并返回执行记录 ID。已有执行占用时返回冲突。"),

            ["GET /api/v1/recycle-bin"] = new(
                "列出回收站项目",
                "返回已移入回收站的资源及其清理状态。"),

            ["GET /api/v1/recycle-bin/search"] = new(
                "分页搜索回收站",
                "按关键字、资源类型、状态、删除时间和清理时间筛选。"),

            ["POST /api/v1/recycle-bin/{id}/restore"] = new(
                "恢复回收站项目",
                "按回收记录 ID 恢复可恢复的资源。"),

            ["DELETE /api/v1/recycle-bin/{id}"] = new(
                "永久清理回收站项目",
                "按回收记录 ID 清理单个资源。"),

            ["POST /api/v1/recycle-bin/batch/purge"] = new(
                "批量清理回收站",
                "提交多个回收记录 ID，返回各项清理结果。"),

            ["GET /api/v1/audit"] = new(
                "查询审计日志",
                "按关键词、类别、状态、操作者、插件或时间范围筛选并分页。"),

            ["GET /api/v1/audit/{id}"] = new(
                "获取审计详情",
                "按记录 ID 返回操作来源、处理结果和变更明细。"),

            ["POST /api/v1/audit/export"] = new(
                "导出审计日志",
                "按所选记录 ID 导出 JSON 文件。"),

            ["GET /api/v1/firewall/rules/search"] = new(
                "分页搜索防火墙规则",
                "按关键字和启用状态筛选 IP 或网段规则。"),

            ["GET /api/v1/account-directories"] = new(
                "搜索可访问的邮箱目录",
                "分页返回当前身份可查看账号或别名的邮件域。"),

            ["GET /api/v1/domains/{id}/mailbox-settings"] = new(
                "获取域邮箱默认配置",
                "返回指定域的新邮箱文件夹默认设置。"),

            ["PUT /api/v1/domains/{id}/mailbox-settings"] = new(
                "保存域邮箱默认配置",
                "更新指定域的新邮箱默认文件夹。"),

            ["GET /api/v1/domains/{id}/mailbox-folders"] = new(
                "获取域邮箱文件夹配置",
                "返回指定域的文件夹配置和相关迁移状态。"),

            ["POST /api/v1/domains/{id}/mailbox-folders"] = new(
                "新建域邮箱文件夹",
                "为指定域添加文件夹配置。"),

            ["PUT /api/v1/domains/{id}/mailbox-folders/order"] = new(
                "调整域邮箱文件夹顺序",
                "按提交顺序更新指定域的文件夹排列。"),

            ["POST /api/v1/domains/{id}/mailbox-folders/deletion-preview"] = new(
                "预览删除文件夹的影响",
                "检查待删文件夹涉及的邮箱和邮件，返回删除前的影响范围。"),

            ["POST /api/v1/domains/{id}/mailbox-folders/deletions"] = new(
                "提交域文件夹删除任务",
                "创建后台任务以处理待删除文件夹及其中邮件。"),

            ["POST /api/v1/domains/{id}/mailbox-folders/deletions/{jobId}/retry"] = new(
                "重试文件夹删除任务",
                "按域 ID 和任务 ID 重新提交失败的删除任务。"),

            ["POST /api/v1/domains/{id}/accounts/batch-disable"] = new(
                "批量停用域邮箱账号",
                "停用指定域内选定的邮箱账号。"),

            ["POST /api/v1/domains/{id}/accounts/batch-enable"] = new(
                "批量启用域邮箱账号",
                "启用指定域内选定的邮箱账号。"),

            ["POST /api/v1/domains/{id}/accounts/batch-delete"] = new(
                "批量删除域邮箱账号",
                "将指定域内选定的邮箱账号移入回收站。"),

            ["GET /api/v1/domains/{id}/aliases/search"] = new(
                "分页搜索域邮箱别名",
                "在指定域内查询别名及其对应账号。"),

            ["POST /api/v1/domains/{id}/aliases/batch-mode"] = new(
                "批量修改别名模式",
                "更新选定别名的收发模式。"),

            ["POST /api/v1/domains/{id}/aliases/batch-delete"] = new(
                "批量删除域邮箱别名",
                "删除指定域内选定的邮箱别名。"),

            ["GET /api/v1/quarantine/pending-count"] = new(
                "统计待审核隔离邮件",
                "返回当前身份有权审核的待处理邮件总数。"),

            ["GET /api/v1/quarantine"] = new(
                "跨域查询隔离邮件",
                "在有权访问的域中按域、关键字、状态和时间范围分页查询。"),

            ["GET /api/v1/quarantine/domains"] = new(
                "查询隔离审核可用域",
                "返回当前身份可用于隔离邮件筛选的邮件域。"),

            ["GET /api/v1/domains/{domainId}/quarantine"] = new(
                "查询域内隔离邮件",
                "在指定域内筛选并分页返回隔离邮件记录。"),

            ["GET /api/v1/domains/{domainId}/quarantine/{id}/raw"] = new(
                "查看隔离邮件原文",
                "按域和记录 ID 获取隔离邮件的原始内容。"),

            ["GET /api/v1/domains/{domainId}/quarantine/{id}/raw/download"] = new(
                "下载隔离邮件原文",
                "将指定隔离邮件以文件形式下载。"),

            ["POST /api/v1/domains/{domainId}/quarantine/{id}/release"] = new(
                "释放隔离邮件",
                "审核通过并释放指定隔离邮件。"),

            ["DELETE /api/v1/domains/{domainId}/quarantine/{id}"] = new(
                "删除隔离邮件",
                "拒绝并删除指定隔离记录中的邮件。"),

            ["DELETE /api/v1/accounts/{id}"] = new(
                "删除邮箱账号",
                "按账号 ID 将邮箱账号移入回收站。"),

            ["GET /api/v1/permissions/domains"] = new(
                "搜索权限适用的邮件域",
                "按权限代码查询当前身份可访问的域，支持关键字和分页。"),

            ["GET /api/v1/permissions/domains/resolve"] = new(
                "解析已选邮件域",
                "按权限代码和所选域 ID 查询对应域名。"),

            ["PUT /api/v1/api-keys/{id}/expiry"] = new(
                "修改 API Key 到期时间",
                "为指定密钥更新到期时间。"),

            ["GET /api/v1/queues/summary"] = new(
                "获取投递队列汇总",
                "按授权路由域统计队列和近 24 小时的投递。仅全域授权返回平均尝试耗时。"),

            ["POST /api/v1/queues/batch/retry"] = new(
                "批量重试投递",
                "仅重试 queue.manage 授权域内的任务。受限账号提交越权 ID 时整批返回 404。"),

            ["POST /api/v1/queues/batch/delete"] = new(
                "批量删除投递任务",
                "仅删除 queue.manage 授权域内的任务。受限账号提交越权 ID 时整批返回 404。"),

            ["POST /api/v1/domains/{domainId}/queue/batch/retry"] = new(
                "批量重试域内投递",
                "对指定域内选定的队列任务发起重试。"),

            ["POST /api/v1/domains/{domainId}/queue/batch/delete"] = new(
                "批量删除域内投递",
                "删除指定域内选定的投递队列任务。"),

            ["GET /api/v1/settings/relay"] = new(
                "获取 Relay 配置",
                "返回中继配置及当前配对信息。"),

            ["PUT /api/v1/settings/relay"] = new(
                "更新 Relay 配置",
                "保存当前服务的 Relay 运行配置。"),

            ["POST /api/v1/settings/relay/invitation"] = new(
                "创建 Relay 配对邀请",
                "生成用于连接中继节点的配对邀请。"),

            ["DELETE /api/v1/settings/relay/invitation"] = new(
                "取消 Relay 配对邀请",
                "撤销当前尚未使用的配对邀请。"),

            ["DELETE /api/v1/settings/relay/pairing"] = new(
                "解除 Relay 配对",
                "移除当前中继节点的配对关系。"),

            ["GET /api/v1/settings/relay/status"] = new(
                "查看 Relay 连接状态",
                "查询中继服务的当前连接状态。"),

            ["POST /api/v1/settings/relay/test"] = new(
                "测试 Relay 连通性",
                "执行一次中继连接诊断并返回结果。"),

            ["GET /api/v1/settings/resources"] = new(
                "获取资源与性能配置",
                "读取资源预设和各项缓存、连接及并发限制。"),

            ["PUT /api/v1/settings/resources"] = new(
                "保存资源与性能配置",
                "更新资源预设或自定义资源参数。"),

            ["GET /api/v1/settings/resources/status"] = new(
                "查询资源配置运行状态",
                "返回各进程上报的资源配置和运行数据。"),

            ["GET /api/v1/security/events"] = new(
                "分页查询安全事件",
                "按类别、处理结果、来源关键词和起始时间筛选安全事件。"),

            ["GET /api/v1/security/events/trend"] = new(
                "获取安全事件趋势",
                "返回最近 24 小时或 7 天的登录失败和邮件隔离次数。"),

            ["GET /api/v1/security/connection-protection"] = new(
                "获取连接与登录防护配置",
                "返回 SMTP 和 IMAP 的失败阈值、封禁时长及连接配额。"),

            ["PUT /api/v1/security/connection-protection"] = new(
                "保存连接与登录防护配置",
                "更新各协议的登录封禁、连接配额和认证前超时等参数。"),

            ["GET /api/v1/security/connection-protection/status"] = new(
                "查询防护运行状态",
                "返回服务实例上报的连接保护和封禁统计。"),

            ["GET /api/v1/settings/cache/account-login"] = new(
                "获取邮箱登录缓存设置",
                "返回邮箱密码登录缓存的有效期等配置。"),

            ["PUT /api/v1/settings/cache/account-login"] = new(
                "保存邮箱登录缓存设置",
                "更新邮箱密码登录缓存配置。"),

            ["GET /api/v1/settings/cache-status"] = new(
                "查询缓存运行状态",
                "返回管理后台可查看的缓存运行信息。"),

            ["GET /api/v1/settings/smtp"] = new(
                "获取 SMTP 服务设置",
                "读取 SMTP 服务的全局运行参数。"),

            ["PUT /api/v1/settings/smtp"] = new(
                "保存 SMTP 服务设置",
                "更新 SMTP 服务的全局运行参数。"),

            ["GET /api/v1/plugins"] = new(
                "列出已发现插件",
                "返回插件标识、加载状态和顺序信息。"),

            ["PUT /api/v1/plugins/order"] = new(
                "调整插件顺序",
                "保存插件的执行顺序覆盖配置。"),

            ["GET /api/v1/plugins/{id}/configuration"] = new(
                "获取插件配置",
                "读取指定插件的配置定义和值。"),

            ["PUT /api/v1/plugins/{id}/configuration"] = new(
                "保存插件配置",
                "更新指定插件的运行参数。"),

            ["GET /api/v1/settings/message-templates/defaults"] = new(
                "获取内置消息模板",
                "返回产品自带的通知和退信模板。"),

            ["POST /api/v1/settings/message-templates/preview"] = new(
                "预览消息模板",
                "用示例数据渲染提交的主题和模板内容。"),

            ["GET /api/v1/domains/{id}/account-directory"] = new(
                "获取域邮箱目录信息",
                "返回域名称、可见配额以及当前身份可执行的目录操作。"),

            ["GET /api/v1/domains/{id}/account-directory/search"] = new(
                "搜索域邮箱目录",
                "按地址关键字和启用状态分页查询账号及关联别名。"),

            ["GET /api/v1/domains/{id}/account-directory/accounts/{accountId}"] = new(
                "获取目录中的邮箱账号",
                "按域和账号 ID 返回当前权限下可见的账号与别名信息。"),

            ["GET /api/v1/domains/{id}/account-directory/aliases"] = new(
                "查询目录中的邮箱别名",
                "按目标账号、待绑定状态或关键字分页筛选别名。"),

            ["GET /api/v1/domains/{id}/account-directory/targets"] = new(
                "搜索别名可绑定的账号",
                "按邮箱地址分页搜索指定域内已启用的账号。"),

            ["GET /api/v1/health"] = new(
                "检查服务健康状态",
                "检查管理 API 与数据库连接是否可用，返回当前服务健康状态。"),
            ["POST /api/v1/auth/token"] = new(
                "获取访问令牌",
                "使用后台管理员用户名和密码换取 JWT Bearer Token，用于调用受保护的管理 API。"),

            ["GET /api/v1/firewall/rules"] = new(
                "查询防火墙规则",
                "返回后台防火墙规则列表，包括 CIDR、启用状态和备注。"),
            ["POST /api/v1/firewall/rules"] = new(
                "创建防火墙规则",
                "新增一条 IP 或网段防火墙规则，用于控制服务访问来源。"),
            ["PUT /api/v1/firewall/rules/{id}"] = new(
                "更新防火墙规则",
                "按规则 ID 修改防火墙规则的启用状态和备注信息。"),
            ["DELETE /api/v1/firewall/rules/{id}"] = new(
                "删除防火墙规则",
                "按规则 ID 删除指定防火墙规则。"),

            ["GET /api/v1/domains"] = new(
                "查询域名列表",
                "返回当前账号有权限查看的邮件域名列表。"),
            ["GET /api/v1/domains/search"] = new(
                "搜索域名",
                "按关键字、启用状态、证书状态、出站模式和到期状态分页搜索域名。"),
            ["GET /api/v1/domains/{id}"] = new(
                "获取域名详情",
                "按域名 ID 获取域名配置、状态和基础详情。"),
            ["POST /api/v1/domains"] = new(
                "创建域名",
                "创建新的 Direct MX 邮件域名，并可同时设置 DKIM 私钥路径。"),
            ["PATCH /api/v1/domains/{id}"] = new(
                "修改域名",
                "按域名 ID 局部更新启用状态和 DKIM 配置。"),
            ["DELETE /api/v1/domains/{id}"] = new(
                "删除域名",
                "按域名 ID 删除指定邮件域名及其相关配置。"),
            ["POST /api/v1/domains/batch/delete"] = new(
                "批量删除域名",
                "按域名 ID 列表批量删除多个邮件域名。"),
            ["PUT /api/v1/domains/{id}/details"] = new(
                "保存域名完整配置",
                "保存域名主机名、SMTP 主机名、出站 IP、启用状态和同域直投策略。"),
            ["PUT /api/v1/domains/{id}/quota"] = new(
                "设置域名配额",
                "按域名 ID 更新域名级邮件存储配额。"),
            ["POST /api/v1/domains/{id}/certificate/inspect-upload"] = new(
                "检查上传证书",
                "上传证书和私钥进行解析校验，但不保存证书文件。"),
            ["POST /api/v1/domains/{id}/certificate/upload"] = new(
                "上传并保存证书",
                "上传证书和私钥，校验通过后绑定到指定域名。"),
            ["POST /api/v1/domains/{id}/certificate/inspect-path"] = new(
                "检查证书路径",
                "读取服务器本地证书和私钥路径并校验证书内容。"),
            ["PUT /api/v1/domains/{id}/certificate/path"] = new(
                "绑定证书路径",
                "将服务器本地证书和私钥路径绑定到指定域名。"),
            ["DELETE /api/v1/domains/{id}/certificate"] = new(
                "删除域名证书",
                "移除指定域名当前绑定的 TLS 证书配置。"),
            ["GET /api/v1/domains/{id}/dns"] = new(
                "获取 DNS 配置",
                "返回指定域名的 DNS 建议配置和当前保存值。"),
            ["PUT /api/v1/domains/{id}/dns"] = new(
                "保存 DNS 配置",
                "保存指定域名的 DNS 相关设置。"),
            ["POST /api/v1/domains/{id}/dkim"] = new(
                "生成 DKIM 配置",
                "为指定域名生成 DKIM selector、私钥和对应 DNS 记录。"),
            ["POST /api/v1/domains/{id}/dns/validate"] = new(
                "校验 DNS 配置",
                "校验指定域名已保存的 DNS 配置是否满足邮件收发要求。"),
            ["GET /api/v1/domains/{id}/dns/check"] = new(
                "获取 DNS 检查结果",
                "返回指定域名当前 DNS 检查状态和诊断结果。"),
            ["POST /api/v1/domains/{id}/dns/check"] = new(
                "执行 DNS 检查",
                "立即对指定域名执行 DNS 检查并返回结果。"),
            ["POST /api/v1/domains/batch/dns-check"] = new(
                "批量执行 DNS 检查",
                "对多个域名批量执行 DNS 检查。"),
            ["GET /api/v1/domains/{id}/health"] = new(
                "获取域名健康状态",
                "返回指定域名的证书、DNS、账号和投递健康概览。"),

            ["GET /api/v1/domains/{id}/accounts"] = new(
                "查询域名账号",
                "返回指定域名下的邮箱账号列表。"),
            ["GET /api/v1/domains/{id}/accounts/search"] = new(
                "搜索域名账号",
                "按关键字、启用状态、配额状态和分页参数搜索域名内邮箱账号。"),
            ["POST /api/v1/domains/{id}/accounts"] = new(
                "创建域名账号",
                "在指定域名下创建邮箱账号，并设置初始密码和可选配额。"),
            ["GET /api/v1/domains/{id}/aliases"] = new(
                "查询域名别名",
                "返回指定域名下的邮箱别名列表。"),
            ["POST /api/v1/domains/{id}/aliases"] = new(
                "创建域名别名",
                "在指定域名下创建邮箱别名并绑定目标账号。"),
            ["PUT /api/v1/domains/{id}/aliases/{aliasId}"] = new(
                "更新域名别名",
                "修改指定域名下别名的本地部分、目标账号或收发模式。"),
            ["GET /api/v1/domains/{id}/dns/mail-test"] = new(
                "查询域名收发验收",
                "返回最新一封验收邮件的外发状态、路由、TLS 和回信确认。"),
            ["POST /api/v1/domains/{id}/dns/mail-test"] = new(
                "发起域名收发验收",
                "使用当前域名的已启用邮箱作为回信地址，向指定站外地址投递一封验收邮件。"),
            ["GET /api/v1/operations/deliveries"] = new(
                "查询运维邮件与投递",
                "按邮件 ID、Message-ID、任务 ID、收发地址、认证账号、时间、投递状态、错误和回收状态分页查询。包含没有外发任务的现存邮件。"),
            ["GET /api/v1/operations/messages/{id}/headers"] = new(
                "仅查看邮件头",
                "读取邮件头并记录审计。需要运维邮件内容读取权限。"),
            ["GET /api/v1/operations/messages/{id}/recipient-tracking"] = new(
                "按收件人查询邮件投递",
                "分页返回原始收件地址、本地邮箱副本、隔离记录和远端投递结果。"),
            ["GET /api/v1/domains/{id}/rules"] = new(
                "查询邮件规则",
                "返回指定域名下的收信或发信邮件规则；direction=Incoming 为收信规则，Outgoing 为发信规则。"),
            ["PUT /api/v1/domains/{id}/rules/order"] = new(
                "调整邮件规则顺序",
                "按规则 ID 顺序重新排列指定方向的邮件规则；发信规则的顺序决定拒绝与转发的执行先后。"),
            ["GET /api/v1/domains/{id}/rule-folders"] = new(
                "查询规则文件夹",
                "返回指定域名账号可用于邮件规则动作的文件夹列表。"),
            ["POST /api/v1/domains/{id}/rules"] = new(
                "创建邮件规则",
                "在指定域名下创建邮件处理规则。"),
            ["POST /api/v1/domains/{id}/rules/preview"] = new(
                "试运行邮件规则",
                "用现存邮件对比已保存规则和草稿，返回逐项条件结果及拟执行动作。需要域规则列表及运维邮件原文权限。"),
            ["PUT /api/v1/domains/{id}/rules/{ruleId}"] = new(
                "更新邮件规则",
                "修改指定域名下邮件规则的条件、动作和启用状态。"),
            ["DELETE /api/v1/domains/{id}/rules/{ruleId}"] = new(
                "删除邮件规则",
                "删除指定域名下的一条邮件规则。"),
            ["GET /api/v1/domains/{id}/audit"] = new(
                "查询域名审计日志",
                "返回指定域名相关的管理操作和系统审计记录。"),

            ["GET /api/v1/accounts"] = new(
                "查询全局账号",
                "返回当前账号有权限查看的邮箱账号列表。"),
            ["POST /api/v1/accounts"] = new(
                "创建全局账号",
                "使用完整邮箱地址创建邮箱账号，并设置密码和可选配额。"),
            ["POST /api/v1/accounts/{id}/password"] = new(
                "重置账号密码",
                "按账号 ID 更新邮箱账号登录密码。"),
            ["PATCH /api/v1/accounts/{id}"] = new(
                "修改账号状态",
                "按账号 ID 更新邮箱账号启用状态和存储配额。"),
            ["GET /api/v1/aliases"] = new(
                "查询全局别名",
                "返回当前账号有权限查看的邮箱别名列表。"),
            ["POST /api/v1/aliases"] = new(
                "创建全局别名",
                "使用完整邮箱地址创建邮箱别名并绑定目标账号。"),
            ["DELETE /api/v1/aliases/{id}"] = new(
                "删除全局别名",
                "按别名 ID 删除指定邮箱别名。"),

            ["GET /api/v1/permissions/catalog"] = new(
                "查询权限目录",
                "返回系统支持的权限分组、权限代码和权限说明。"),
            ["GET /api/v1/admins"] = new(
                "查询管理员",
                "返回后台管理员账号列表。"),
            ["POST /api/v1/admins"] = new(
                "创建管理员",
                "创建后台管理员账号，并可同时写入初始授权。"),
            ["PATCH /api/v1/admins/{id}"] = new(
                "更新管理员",
                "按管理员 ID 修改用户名、启用状态和可选密码。"),
            ["DELETE /api/v1/admins/{id}"] = new(
                "删除管理员",
                "按管理员 ID 删除后台管理员账号。"),
            ["GET /api/v1/admins/{id}/grants"] = new(
                "查询管理员授权",
                "返回指定管理员账号拥有的权限授权列表。"),
            ["PUT /api/v1/admins/{id}/grants"] = new(
                "替换管理员授权",
                "用请求中的授权列表整体替换指定管理员账号的权限。"),
            ["POST /api/v1/admins/me/password"] = new(
                "修改当前管理员密码",
                "当前登录管理员使用旧密码修改自己的后台登录密码。"),

            ["GET /api/v1/api-keys"] = new(
                "查询 API Key",
                "返回已创建 API Key 的名称、前缀、状态和使用时间。"),
            ["POST /api/v1/api-keys"] = new(
                "创建 API Key",
                "创建新的 API Key，并按请求授予接口访问权限。密钥明文只返回一次。"),
            ["DELETE /api/v1/api-keys/{id}"] = new(
                "删除 API Key",
                "按 API Key ID 删除指定访问密钥。"),
            ["POST /api/v1/api-keys/{id}/refresh"] = new(
                "刷新 API Key",
                "重新生成指定 API Key 的密钥明文，旧值会立即失效。"),
            ["GET /api/v1/api-keys/{id}/grants"] = new(
                "查询 API Key 授权",
                "返回指定 API Key 拥有的权限授权列表。"),
            ["PUT /api/v1/api-keys/{id}/grants"] = new(
                "替换 API Key 授权",
                "用请求中的授权列表整体替换指定 API Key 的权限。"),

            ["GET /api/v1/queues"] = new(
                "查询投递队列",
                "仅返回 queue.read 或 queue.manage 授权路由域内的投递任务和历史记录。搜索、总数和分页使用同一范围。"),
            ["GET /api/v1/queues/{id}/raw"] = new(
                "获取原始邮件",
                "按投递任务 ID 返回队列中的原始邮件，headersOnly=true 时仅返回邮件头。"),
            ["GET /api/v1/queues/{id}/attempts"] = new(
                "查询投递尝试",
                "返回指定投递任务的分阶段 Direct MX 尝试、远端响应与 TLS 诊断。"),
            ["POST /api/v1/queues/{id}/retry"] = new(
                "重试投递任务",
                "立即将指定失败或待处理投递任务重新加入投递流程。"),
            ["DELETE /api/v1/queues/{id}"] = new(
                "删除投递任务",
                "按投递任务 ID 从队列中删除指定任务。"),
            ["GET /api/v1/delivery/tls-reports"] = new(
                "查询 TLS 报告投递",
                "按状态、关键字和分页参数返回 TLS-RPT 聚合报告投递记录。"),
            ["GET /api/v1/delivery/tls-reports/{id}"] = new(
                "获取 TLS 报告详情",
                "返回指定 TLS-RPT 聚合报告的投递状态和 JSON 正文。"),
            ["POST /api/v1/delivery/tls-reports/{id}/retry"] = new(
                "重试 TLS 报告投递",
                "为等待重试或重试耗尽的 TLS-RPT 报告安排立即投递。需要 UUID Idempotency-Key；重复请求不会再次变更投递或写审计。正在发送或已完成时返回 409。"),
            ["GET /api/v1/domains/{domainId}/queue"] = new(
                "查询域名投递队列",
                "按域名、关键字、状态和分页参数查询投递任务。"),
            ["GET /api/v1/domains/{domainId}/queue/{id}/raw"] = new(
                "获取域名队列原始邮件",
                "返回指定域名下投递任务的原始邮件，headersOnly=true 时仅返回邮件头。"),
            ["POST /api/v1/domains/{domainId}/queue/{id}/retry"] = new(
                "重试域名投递任务",
                "重新投递指定域名下的一条投递任务。"),
            ["DELETE /api/v1/domains/{domainId}/queue/{id}"] = new(
                "删除域名投递任务",
                "删除指定域名下的一条投递队列任务。"),

            ["GET /api/v1/settings/delivery"] = new(
                "获取投递设置",
                "返回后台邮件投递批量大小、租约、重试次数和轮询间隔设置。"),
            ["PUT /api/v1/settings/delivery"] = new(
                "保存投递设置",
                "更新后台邮件投递批量大小、租约、重试次数和轮询间隔。"),
            ["GET /api/v1/settings/mailboxes"] = new(
                "获取邮箱默认设置",
                "返回新邮箱账号默认创建的文件夹列表。"),
            ["PUT /api/v1/settings/mailboxes"] = new(
                "保存邮箱默认设置",
                "更新新邮箱账号默认创建的文件夹列表。"),
            ["GET /api/v1/settings/message-templates"] = new(
                "获取通知模板设置",
                "返回系统通知发件人名称和失败通知模板。"),
            ["PUT /api/v1/settings/message-templates"] = new(
                "保存通知模板设置",
                "更新系统通知发件人名称和失败通知模板内容。"),
            ["GET /api/v1/settings/certificates"] = new(
                "获取证书选择设置",
                "返回默认邮件主机名和证书回退策略设置。"),
            ["PUT /api/v1/settings/certificates"] = new(
                "保存证书选择设置",
                "更新默认邮件主机名和单证书回退策略。"),
            ["GET /api/v1/diagnostics/dns"] = new(
                "执行 DNS 诊断",
                "按域名和可选 DKIM selector 执行 DNS 诊断并返回检测结果。")
        };

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var key = GetOperationKey(context);
        if (key == "POST /api/v1/delivery/tls-reports/{id}/retry")
        {
            operation.Parameters ??= [];
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "Idempotency-Key",
                In = ParameterLocation.Header,
                Required = true,
                Description = "本次手动重试的 UUID。网络重发时复用同一值。"
            });
        }
        if (Descriptions.TryGetValue(key, out var text))
        {
            operation.Summary = text.Summary;
            operation.Description = text.Description;
            return;
        }

        operation.Summary = $"{context.ApiDescription.HttpMethod} {context.ApiDescription.RelativePath}";
        operation.Description = "MailServer 管理 API。";
    }

    private static string GetOperationKey(OperationFilterContext context)
    {
        var method = context.ApiDescription.HttpMethod?.ToUpperInvariant() ?? "GET";
        var path = context.ApiDescription.RelativePath ?? string.Empty;
        var queryStart = path.IndexOf('?', StringComparison.Ordinal);
        if (queryStart >= 0)
        {
            path = path[..queryStart];
        }

        path = path.Trim('/');
        path = Regex.Replace(path, "\\{([^}:]+):[^}]+\\}", "{$1}");
        return $"{method} /{path}";
    }

    private sealed record OperationText(string Summary, string Description);
}
