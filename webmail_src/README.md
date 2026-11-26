# Webmail 第一阶段

浏览器通过 HTTPS 访问此目录下的 ASP.NET Core 网关。网关通过一条共享的 HTTP/2 gRPC channel 访问配置指定的 MailServer。网关构建时读取 [MailServer 项目维护的 Protobuf 契约](../src/MailServer.Api/Protos/webmail.proto)，生成客户端并独立发布。

MailServer 使用现有邮箱账号认证，每次读取时校验账号状态和资源归属。网关在内存中存放短期凭据，浏览器的 `__Host-Webmail` Cookie 只包含会话 ID。退出会立即移除当前网关会话。凭据过期或网关进程重启后需要重新登录。每个网关实例维护自己的会话，多实例部署需要会话亲和性。

桌面端采用深色工作区，侧栏显示文件夹，主区并排显示邮件列表和阅读区。手机端阅读时独立显示正文，返回后可继续浏览当前文件夹或搜索结果。邮件列表上方可搜索和打开高级筛选。

ASP.NET Core 从 `wwwroot` 托管 Vue 单页应用，并在 `/api/webmail` 提供会话和邮件 API。文件夹切换、读信、搜索、分页和浏览器前进后退只请求数据，同一列表内读信时保留列表位置。原有 `/mail` 和 `/mail/{id}` 链接仍可直接打开。Vue 3.5.42 的浏览器运行时和 MIT 许可随网关发布，构建、发布和运行 Webmail 均无须 Node.js。

界面布局和部分图标改编自 [Mail-0/Zero](https://github.com/Mail-0/Zero/tree/4b642dfd9890a1fdcb1b98a177fe74ca3142c445)。图标的 [MIT 许可声明](wwwroot/zero-ui-LICENSE.txt) 随网关静态文件发布。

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

跨机器部署时，将示例中的 `WebmailGrpc` 段合并到实例配置，填入 PEM 证书链、私钥及实际绑定地址。可通过 `WebmailGrpc__Certificate__PrivateKeyPassword` 传入加密私钥的密码。管理端口和 gRPC 端口必须不同。网关按配置地址验证 gRPC 服务端证书，签发证书的 CA 需要受网关运行环境信任。[MailServer 配置示例](mailserver.webmail.example.json)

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

运行发布目录前按上节配置地址和证书。将 Client 源码单独搬到其他构建环境时，将同一版本的 `webmail.proto` 随源码交给构建环境，通过 `-p:WebmailProto=/absolute/path/webmail.proto` 指定契约文件。

## 验收

1. 使用两个独立浏览器配置文件同时登录 `alice@demo.example.test` 与 `support@demo.example.test`。确认两边的邮箱地址、文件夹和邮件分别属于当前账号。
2. 在 Alice 收件箱搜索「欢迎」，再选择「整个邮箱」搜索「演示环境」。在 Support 收件箱打开「工单 #DEMO-001：检查邮箱配置」，下载 `demo-checklist.txt`，返回后确认邮件仍显示未读。
3. 在 Alice 会话访问 Support 的阅读和附件链接，应显示资源不可用。退出 Alice 并确认 Support 会话仍然有效。可将测试实例的 `WebmailGrpc__CredentialMinutes` 设为 `1` 验证会话过期后返回登录页。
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

HTML 正文在隔离的 iframe 中显示，保留基本文本和表格格式，禁止图片加载、脚本、表单及外部资源。纯文本以原样换行显示。每种正文最多显示 1,048,576 个 UTF-16 代码单元。附件由 MailServer 解码后通过 gRPC 流发送，网关以下载响应逐块转发。
