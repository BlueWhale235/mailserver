# 官方 Webmail

浏览器通过 HTTPS 访问此目录下的 ASP.NET Core 网关。网关通过一条共享的 HTTP/2 gRPC channel 访问配置指定的 MailServer。网关构建时读取 [MailServer 项目维护的 Protobuf 契约](../src/MailServer.Api/Protos/webmail.proto)，生成客户端并独立发布。

MailServer 每次访问邮箱时校验会话、账号状态和资源归属。浏览器的 `__Host-Webmail` 安全 Cookie 持有随机会话凭证，主库只存其摘要。网关按需更新短期 gRPC 凭证，重启后可恢复有效会话。不同浏览器分别管理，退出仅撤销当前会话。多实例部署需共享主库和对应服务的 ASP.NET Core Data Protection 密钥环及应用标识。详见[会话与投递升级说明](../docs/session-delivery-upgrade.md)。

桌面端采用浅色工作区，侧栏显示文件夹，主区并排显示邮件列表和阅读区。手机端阅读时独立显示正文，返回后可继续浏览当前文件夹或搜索结果。顶部可以搜索邮件，列表支持筛选未读和批量操作。

ASP.NET Core 从 `wwwroot` 托管 Vue 单页应用，并在 `/api/webmail` 提供会话和邮件 API。文件夹切换、读信、搜索、分页和浏览器前进后退只请求数据，同一列表内读信时保留列表位置。原有 `/mail` 和 `/mail/{id}` 链接仍可直接打开。Vue 3.5.42 的浏览器运行时和 MIT 许可随网关发布，构建、发布和运行 Webmail 均无须 Node.js。

界面布局和部分图标改编自 [Mail-0/Zero](https://github.com/Mail-0/Zero/tree/4b642dfd9890a1fdcb1b98a177fe74ca3142c445)。图标的 [MIT 许可声明](wwwroot/zero-ui-LICENSE.txt) 随网关静态文件发布。

## 写信与协作

- 写信、回复、全部回复、转发和继续编辑草稿都使用 [RichEditor](frontend/src/RichEditor.vue)。支持格式刷、字体、颜色、高亮、列表、缩进、对齐、撤销重做、导入纯文本、插入图片和预览。粘贴内容按纯文本处理。正文图片转换为内嵌 MIME 资源。
- 回复默认带 HTML 原文块，列出发件人、时间、收件人、抄送和主题。写信窗口可以改为 `>>>` 逐行引用或不带原文。纯文本阅读器可以使用邮件中的纯文本版本。已存在于原始正文里的符号会保留。
- 支持抄送、密送、请求回执和手动保存草稿。已保存的回复和转发中记录原邮件副本 ID，发送时再读取原文。移动或删除原邮件可能导致该草稿无法继续引用。重新保存或发送后清理旧草稿。
- 单封邮件最多 100 个不同收件地址、主页面支持 50 个普通附件，总计不超过 12 MiB。正文最多 1048576 个 UTF-16 单元，编辑器 HTML 连同嵌入图片编码最多 2097152 个单元。超限可将图片改为附件。
- 在阅读页手动切换已读和星标、移动、归档或移入已删除。侧栏提供新建文件夹、会议邀请和邮箱设置。回执与一键退订需确认。邮件里的联系人卡片支持点击地址写信。会议操作范围见[接口说明](../docs/webmail-mail-features.md)。
- 发送成功表示服务器已接收。已发送副本、外域投递和自动回复需要运行同一配置的 Worker。部署时先完成数据库迁移，再同步升级 MailServer 和网关。

## 彩色旗标

在邮件列表右键、点击每行右侧的更多按钮或旗标，也可在邮件行按 Shift+F10。悬停或点击「标色」展开七色旗标，手机上点「返回」回到主菜单。按上下键切换操作，右键展开子菜单，回车确认，Esc 逐级关闭。在已勾选的邮件上打开菜单可以批量改色，最多 100 封。打开菜单不会把邮件标为已读。

颜色遵循 [RFC 9979 第 3 节](https://www.rfc-editor.org/rfc/rfc9979.html#section-3)。左键点击星标显示黄色星星，右键星标或在「更多」中选择「标色」可直接打开选色菜单。普通星标与红色旗标的标准颜色位相同，Webmail 用额外的 `$WebmailRed` 关键词记住主动选择的红色，未区分的旧邮件显示黄色星星。星标与旗标使用同一个 `\Flagged` 状态，颜色由 `$MailFlagBit0` 至 `$MailFlagBit2` 表示，按低位到高位编码。数值 0 到 6 依次为红、橙、黄、绿、蓝、紫、灰。未设置星标时忽略颜色，数值 7 显示为未指定颜色。清除旗标同时移除星标与三个颜色位。仅支持普通星标的客户端仍能识别已标记邮件。

## 修改编辑器

网关优先加载 `wwwroot/app` 中的完整 Vue 邮件工作台。`wwwroot/editor` 供备用页面使用。修改 `frontend/src` 后从仓库根目录执行以下命令，连同产物一起发布。组件与页面共用 Vue 运行时。独立构建网关时保留仓库中的共享文件 `src/MailServer.Api/Webmail/EditorFormat.cs`，它负责约束允许的格式和图片。

```powershell
npm --prefix webmail_src/frontend ci
npm --prefix webmail_src/frontend run build
```

## WSL 启动

在 WSL 使用仓库 `global.json` 指定的 .NET 10 SDK。MailServer 首次构建管理界面还需要 Node.js 和 npm。以下命令从仓库根目录运行，并使用 OpenSSL 生成本网关本地证书。

### 1. 准备 MailServer 数据

已有实例可直接使用原配置、邮箱账号和邮件。新建隔离的 SQLite 演示实例时，运行以下命令。初始化会写入两个演示域、三个邮箱账号和本地演示邮件。两条密码设置命令使用不同的 Snowflake 进程槽位，以便连续运行。

```bash
cfg="$PWD/data/webmail-local/mailserver.json"
dotnet run --project src/MailServer.Cli -- init --config "$cfg" --seed-demo --non-interactive --http-port 8080
read -rsp 'Alice 测试密码：' alice_password; echo
Snowflake__ProcessSlot=6 dotnet run --project src/MailServer.Cli -- account password alice@demo.example.test --config "$cfg" --password "$alice_password"
read -rsp 'Support 测试密码：' support_password; echo
Snowflake__ProcessSlot=7 dotnet run --project src/MailServer.Cli -- account password support@demo.example.test --config "$cfg" --password "$support_password"
unset alice_password support_password
```

### 2. 启动 MailServer

在一个 WSL 终端启动 MailServer。下例使用显式允许的本机明文 HTTP/2，供同一 WSL 实例内的网关联调。管理界面仍使用其独立端口。已有实例请将 `MAILSERVER_CONFIG` 指向对应配置。

```bash
MAILSERVER_CONFIG="$PWD/data/webmail-local/mailserver.json" \
WebmailGrpc__Enabled=true \
WebmailGrpc__AllowInsecureLoopback=true \
dotnet run --project src/MailServer.Api --no-launch-profile
```

SMTP 和 IMAP 可按已有方式启动，并使用同一个实例配置和邮件存储。

跨机器部署可在两端使用同一部署密钥。MailServer 设置 `WebmailGrpc:MtlsSecret`，网关设置 `Webmail:MtlsSecret` 和实际的 HTTPS 上游地址。环境变量分别为 `WebmailGrpc__MtlsSecret` 和 `Webmail__MtlsSecret`。已有密钥可继续使用，首次部署用 `scripts/new-webmail-mtls-secret.ps1` 生成。两端根据部署密钥签发各自的证书并验证对端，gRPC 监听器需要使用与管理端口不同的端口。

使用 PEM 模式时，两端留空 `MtlsSecret`。MailServer 配置证书链和私钥，通过 `WebmailGrpc__Certificate__PrivateKeyPassword` 传入加密私钥的密码。网关按上游地址验证服务端证书，签发 CA 需要受网关运行环境信任。[MailServer 配置示例](mailserver.webmail.example.json)

### 3. 启动 Webmail 网关

在另一个 WSL 终端生成本地浏览器证书。将 `webmail.crt` 导入验收浏览器信任的证书库，或者用自己的受信任证书和对应 PFX。

```bash
mkdir -p data/webmail-local
work="$PWD/data/webmail-local"
umask 077
openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj '/CN=localhost' \
  -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1' \
  -keyout "$work/webmail.key" -out "$work/webmail.crt"
read -rsp '本地 PFX 密码：' WEBMAIL_PFX_PASSWORD; echo
export WEBMAIL_PFX_PASSWORD
openssl pkcs12 -export -inkey "$work/webmail.key" -in "$work/webmail.crt" \
  -out "$work/webmail.pfx" -passout env:WEBMAIL_PFX_PASSWORD

Webmail__MailServerAddress=http://127.0.0.1:7443 \
Webmail__AllowInsecureLoopback=true \
Kestrel__Certificates__Default__Path="$work/webmail.pfx" \
Kestrel__Certificates__Default__Password="$WEBMAIL_PFX_PASSWORD" \
dotnet run --project webmail_src/Webmail.Gateway.csproj --no-launch-profile
```

打开 [https://localhost:7444](https://localhost:7444)。部署环境使用 [网关配置](appsettings.json)设置 `Webmail:MailServerAddress`、`Kestrel:Endpoints:Https:Url`、HTTPS 证书及 `AllowedHosts`。浏览器入口始终要求 HTTPS。HTTP gRPC 仅可显式启用于环回地址。

## 独立构建与部署

```bash
dotnet build webmail_src/Webmail.Gateway.csproj -c Release
dotnet publish webmail_src/Webmail.Gateway.csproj -c Release -o artifacts/webmail
cd artifacts/webmail
dotnet Webmail.Gateway.dll
```

运行发布目录前按上节配置地址和证书。将 Client 源码单独搬到其他构建环境时，将同版本的 `webmail.proto` 与 `WebmailMutualTls.cs` 放在同一目录，通过 `-p:WebmailProto=/absolute/path/webmail.proto` 指定契约文件。

## 验收

在仓库根目录一次执行 `pwsh -NoProfile -File scripts/test-mail.ps1 -WslDocker`。详见[统一验收](../docs/mail-acceptance.md)。以下手动步骤供单独排查权限、分页和过期行为时使用。

1. 使用两个独立浏览器配置文件同时登录 `alice@demo.example.test` 与 `support@demo.example.test`。确认两边的邮箱地址、文件夹和邮件分别属于当前账号。
2. 在 Alice 收件箱搜索「欢迎」，再搜索「演示环境」。在 Support 收件箱打开「工单 #DEMO-001：检查邮箱配置」，下载 `demo-checklist.txt`，返回后确认邮件已读。
3. 在 Alice 会话访问 Support 的阅读和附件链接，应显示资源不可用。退出 Alice 并确认 Support 会话仍然有效。将测试实例的 `WebmailGrpc__CredentialMinutes` 设为 `1`，等待超过一分钟后确认仍可访问邮箱。撤销设备后，下一次邮箱请求应提示重新登录。
4. 可用 `grpcurl` 绕过网关检查服务端授权。通过 `Login` 获取 Alice 和 Support 的凭据，用 Support 凭据调用 `ListFolders`、`ListMessages` 和 `GetMessage` 获得其邮件副本及附件标识，再用 Alice 凭据请求这些资源。

```bash
# 环回明文联调示例。TLS 部署时移除 -plaintext 并使用证书对应的主机名。
rpc() { grpcurl -plaintext -import-path src/MailServer.Api/Protos -proto webmail.proto "$@"; }
rpc -H "authorization: Bearer $alice_credential" \
  -d "{\"messageId\":\"$support_message_id\"}" 127.0.0.1:7443 mailserver.webmail.v1.Webmail/GetMessage
rpc -H "authorization: Bearer $alice_credential" \
  -d "{\"messageId\":\"$support_message_id\",\"attachmentId\":\"$support_attachment_id\"}" \
  127.0.0.1:7443 mailserver.webmail.v1.Webmail/DownloadAttachment
```

两次调用均应返回 `NotFound`。搜索日期按邮件副本的内部日期和 UTC 解释，起止日均包含在内。关键词匹配主题、发件人、To 和 Cc，多个高级筛选条件同时生效。邮件按内部日期及副本 ID 倒序分页。邮件头搜索分批扫描，可通过「继续搜索」查看较早的邮件。

HTML 正文在隔离的 iframe 中显示，保留基本文本和表格格式，只显示允许的内嵌位图，默认阻止远程图片，用户可主动加载。禁止邮件脚本和表单。纯文本以原样换行显示。每种正文最多显示 1,048,576 个 UTF-16 代码单元。附件由 MailServer 解码后通过 gRPC 流发送，网关以下载响应逐块转发。
