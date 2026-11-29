.\scripts\build.ps1 -Configuration Release


.\scripts\publish-portable.ps1 -Runtime linux-x64

.\scripts\publish-portable.ps1 -Runtime win-x64,linux-x64,linux-arm64

bash scripts/build-linux-release.sh v2.0.0

MailServer 和 Webmail Gateway 的发布脚本生成依赖框架的单文件可执行程序。目标主机需要安装对应架构的 ASP.NET Core 10.0 Runtime。部署便携包时请一并复制包中的外部配置和静态资源。

.\scripts\publish-webmail-portable.ps1 -Runtime linux-x64

.\scripts\publish-plugins.ps1 -Configuration Release

插件由 MailServer 加载，发布目录包含入口 DLL、清单和依赖项。
