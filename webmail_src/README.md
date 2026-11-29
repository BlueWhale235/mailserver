# Webmail

浏览器通过 HTTPS 访问此目录下的 ASP.NET Core 网关。网关通过一条共享的 HTTP/2 gRPC channel 访问配置指定的 MailServer。网关构建时读取 [MailServer 项目维护的 Protobuf 契约](../src/MailServer.Api/Protos/webmail.proto)，生成客户端并独立发布。

MailServer 复用 SMTP、IMAP 使用的邮箱账号认证，每次读取时校验账号状态和资源归属。网关在内存中存放短期凭据，浏览器的 `__Host-Webmail` Cookie 只包含会话 ID。退出会立即移除当前网关会话。凭据过期或网关进程重启后需要重新登录。每个网关实例维护自己的会话，多实例部署需要会话亲和性。

桌面端采用深色工作区，侧栏显示文件夹，主区并排显示邮件列表和阅读区。手机端阅读时独立显示正文，返回后可继续浏览当前文件夹或搜索结果。邮件列表上方可搜索和打开高级筛选。

前端源码位于 [frontend/src](frontend/src)，使用 Vue 3 单文件组件。Vite 在构建时预编译组件并输出到 `wwwroot`。ASP.NET Core 托管前端和 `/api/webmail`。文件夹切换、读信、搜索、分页和浏览器前进后退只请求数据，同一列表内读信时保留列表位置。`/mail` 和 `/mail/{id}` 可以直接打开。

## 写信与投递诊断

- 写信可直接输入收件地址，也可搜索同域已启用的邮箱账号，从通讯录批量加入收件人、抄送或密送。
- 点击发送时，网关将上传的附件暂存在 `ASPNETCORE_TEMP` 或系统临时目录，经 gRPC 分块传到 MailServer。MailServer 在本地临时文件中生成 MIME 邮件并执行统一发信规则，处理结束后关闭并删除临时文件。一次最多 10 个附件，原始附件合计不超过 25 MiB，编码后的整封信仍受 SMTP 和存储上限约束。
- 提交成功表示服务已接收邮件。外部地址由 MailServer 的投递队列处理，后续投递结果可在管理后台查看。
- Webmail 内部走 gRPC。读取故障显示对应的 IMAP 操作和响应语义，提交故障显示 SMTP 阶段和状态码，服务端错误附有请求 ID。

界面布局和部分图标改编自 [Mail-0/Zero](https://github.com/Mail-0/Zero/tree/4b642dfd9890a1fdcb1b98a177fe74ca3142c445)。[MIT 许可声明](frontend/licenses/zero-ui-LICENSE.txt) 嵌入前端脚本和网关程序。

## WSL 启动

在 WSL 或 Windows 使用仓库 `global.json` 指定的 .NET 10 SDK。构建前端使用 Node.js 24 和 npm。以下 Bash 命令从仓库根目录运行，并使用 OpenSSL 生成本网关本地证书。

### 1. 准备 MailServer 数据

已有实例保留原配置、邮箱账号和邮件，升级后先通过 `mailserver db update` 对该实例应用迁移。新建隔离的 SQLite 测试实例时，运行以下命令。

```bash
cfg="$PWD/data/webmail-local/mailserver.json"
dotnet run --project src/MailServer.Cli -- init --config "$cfg" --non-interactive --http-port 8080
dotnet run --project src/MailServer.Cli -- domain add demo.example.test --config "$cfg"
read -rsp 'Alice 测试密码：' alice_password; echo
dotnet run --project src/MailServer.Cli -- account create alice@demo.example.test --config "$cfg" --password "$alice_password"
read -rsp 'Support 测试密码：' support_password; echo
dotnet run --project src/MailServer.Cli -- account create support@demo.example.test --config "$cfg" --password "$support_password"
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

拆分运行时，用同一份 `MAILSERVER_CONFIG` 启动 `src/MailServer.Worker`，以处理外部投递和保存已发送副本。`mailserver run all` 已包含这些后台任务。

管理端口和 gRPC 端口必须不同。跨机器部署时，按下方的 mTLS 说明配置独立的 gRPC 监听端口。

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

### 使用域名或内网 IP 访问 Webmail

在运行中的 Webmail 网关所用的 `appsettings.json` 中，将浏览器实际访问的域名或 IP 加到顶层 `AllowedHosts`，各值用分号隔开。填写主机名或 IP，省略协议、端口和路径。如果从其他机器直连网关，将 `Kestrel:Endpoints:Https:Url` 设为网关的实际监听地址，例如 `https://0.0.0.0:7444`。

```json
{
  "AllowedHosts": "localhost;127.0.0.1;webmail.example.com;10.0.0.30",
  "Kestrel": {
    "Endpoints": {
      "Https": {
        "Url": "https://0.0.0.0:7444"
      }
    }
  }
}
```

把示例值替换为实际地址，保留原有证书配置，然后重启网关。浏览器访问 `https://webmail.example.com:7444`，HTTPS 证书应覆盖访问用的域名。若使用 IIS 反向代理且直接访问网关正常、只有代理地址返回 `Bad Request - Invalid Hostname`，再检查 IIS 网站绑定中的主机名和端口。

## 跨机器部署的 mTLS

在构建机用 PowerShell 生成一次部署密钥，并把返回的整行文本提供给两侧。密钥内含该部署的私有签发密钥，按密码保管。每个部署生成自己的值。

```powershell
$webmailMtlsSecret = & .\scripts\new-webmail-mtls-secret.ps1
```

1. 在 MailServer 将 [示例中的 WebmailGrpc 段](mailserver.webmail.example.json)合并到 `mailserver.json`，把 `BindAddress` 改为 Webmail 能访问的服务端地址，在 `WebmailGrpc:MtlsSecret` 填入部署密钥。也可以通过环境变量 `WebmailGrpc__MtlsSecret` 传入。
2. 在 Webmail 将 `Webmail:MailServerAddress` 设置为对应的 HTTPS 地址，例如 `https://10.0.0.20:7443`，在 `Webmail:MtlsSecret` 填入同一个值。对应的环境变量为 `Webmail__MtlsSecret`。
3. 重启两端。双方在各自进程中生成角色证书，并使用部署密钥内的专用 CA 验证对端。系统证书库和 gRPC PEM 文件无需配置。通过 TCP 直连该 gRPC 端口，让 mTLS 握手由两端完成。

浏览器访问 Webmail 的 HTTPS 证书单独走 `Kestrel:Certificates:Default`。使用 PFX 时填 `Path`，可从 `Kestrel__Certificates__Default__Password` 传入密码。使用 PEM 时，将证书链和私钥路径分别填入 `Path` 和 `KeyPath`。

部署密钥有效期为三年。到期前或密钥泄露后，生成新值，在两端同时更新并重启。已有的 PEM gRPC 连接可以继续使用 `WebmailGrpc:Certificate`，此时留空两端的 `MtlsSecret`，并在网关信任签发 gRPC 证书的 CA。

## 独立构建与部署

从仓库根目录使用 PowerShell 构建 Webmail 便携版。默认选择当前平台，也可以一次指定多个平台。

```powershell
.\scripts\publish-webmail-portable.ps1
.\scripts\publish-webmail-portable.ps1 -Runtime win-x64,linux-x64,linux-arm64
.\scripts\publish-webmail-portable.ps1 -Runtime win-x64 -SkipWebmailBuild
```

每个平台的产物位于 `builds/publish/webmail/<运行时>/`，可用 `-Output` 修改输出根目录。一次发布多个平台时，Vue 只编译一次。`-SkipWebmailBuild` 可复用现有的 `webmail_src/wwwroot`。重新发布会把上次的目录保留为 `<运行时>.previous-<标识>`。

部署时先安装对应架构的 ASP.NET Core 10.0 Runtime，再复制整个发布目录。配置包内 `appsettings.json`（或通过环境变量配置 HTTPS 证书和 MailServer gRPC 地址），进入目录后运行 Windows 上的 `.\Webmail.Gateway.exe` 或 Linux 上的 `./Webmail.Gateway`。从 Windows 传到 Linux 后，可用 `chmod +x Webmail.Gateway` 设置执行权限。MailServer 服务端通过仓库的 `scripts/publish-portable.ps1` 独立发布。

Linux 目标机需要发行版提供的 ICU、OpenSSL 等系统库。[Ubuntu 系统依赖说明](https://learn.microsoft.com/dotnet/core/install/linux-ubuntu-install#dependencies)

也可以使用已安装 .NET 运行时的常规发布方式。

```bash
dotnet build webmail_src/Webmail.Gateway.csproj -c Release
dotnet publish webmail_src/Webmail.Gateway.csproj -c Release -o artifacts/webmail
cd artifacts/webmail
dotnet Webmail.Gateway.dll
```

运行发布目录前按上节配置地址和证书。将 Client 源码单独搬到其他构建环境时，把同一版本的 `webmail.proto` 和相邻的 `WebmailMutualTls.cs` 随源码交给构建环境，通过 `-p:WebmailProto=/absolute/path/webmail.proto` 指定契约文件。

`dotnet build` 和 `dotnet publish` 默认构建 Vue。前端开发时可在 `frontend` 运行 `npm ci` 和 `npm run build:watch`，在 ASP.NET Core 地址刷新查看更新。已有构建完成的 `wwwroot` 时，可以加 `-p:SkipWebmailBuild=true` 跳过前端构建。部署发布产物只需 ASP.NET Core 运行时。

## 验收

1. 使用两个独立浏览器配置文件同时登录 `alice@demo.example.test` 与 `support@demo.example.test`。确认两边的邮箱地址、文件夹和邮件分别属于当前账号。
2. 从 Alice 的通讯录选择 Support，发送一封含中文主题和附件的邮件。在 Support 的收件箱搜索并打开邮件，下载附件，返回后确认邮件仍显示未读。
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
