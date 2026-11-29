using MailServer.Domain;
using MySql.Data.MySqlClient;
using MailServer.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.Logging;

return await MailServerCli.RunAsync(args);

/// <summary>
/// 便携部署和运维命令入口。CLI 复用 Infrastructure 服务，避免初始化、迁移和账号管理逻辑分叉。
/// </summary>
internal static class MailServerCli
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            // 命令解析保持轻量，具体校验放到各命令处理器中，便于输出面向运维人员的错误。
            var parsed = CliArguments.Parse(args);
            if ((args.Length == 1 && args[0] == "--version")
                || (parsed.Positionals.Count == 1 && parsed.Positionals[0] == "version"))
            {
                Console.WriteLine(typeof(MailServerCli).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? typeof(MailServerCli).Assembly.GetName().Version?.ToString() ?? "unknown");
                return 0;
            }
            if (parsed.Positionals.Count == 0 || parsed.Positionals[0] is "help" or "--help" or "-h")
            {
                PrintHelp();
                return 0;
            }

            var command = parsed.Positionals[0].ToLowerInvariant();
            return command switch
            {
                "init" => await InitializeAsync(parsed),
                "doctor" => await DoctorAsync(parsed),
                "config" => await ConfigAsync(parsed),
                "db" => await DatabaseAsync(parsed),
                "admin" => await AdminAsync(parsed),
                "domain" => await DomainAsync(parsed),
                "account" => await AccountAsync(parsed),
                "demo" => await DemoAsync(parsed),
                "relay" => await RelayAsync(parsed),
                "run" => await RunHostAsync(parsed),
                _ => Fail($"Unknown command '{command}'.")
            };
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"error: {exception.Message}");
            return 1;
        }
    }

    private static async Task<int> InitializeAsync(CliArguments args)
    {
        var path = GetConfigPath(args);
        if (File.Exists(path) && !args.HasFlag("force"))
            return Fail($"Configuration already exists: {path}. Use --force to replace it.");

        var interactive = !args.HasFlag("non-interactive") && !Console.IsInputRedirected;
        var providerText = args.Get("provider")
            ?? Prompt(interactive, "Database provider (Sqlite/MySql)", "Sqlite");
        if (!Enum.TryParse<DatabaseProvider>(providerText, true, out var provider))
            return Fail("Database provider must be Sqlite or MySql.");
        if (args.HasFlag("seed-demo") && provider != DatabaseProvider.Sqlite)
            return Fail("Demo data can only be seeded into a SQLite instance.");
        var connection = args.Get("connection")
            ?? Prompt(interactive, "Database connection string", DefaultConnection(provider));
        var bind = args.Get("bind") ?? Prompt(interactive, "Admin bind address", "127.0.0.1");
        var httpPort = ParsePort(args.Get("http-port") ?? Prompt(interactive, "Admin HTTP port (0 disables)", "8080"), allowZero: true);
        var httpsPort = ParsePort(args.Get("https-port") ?? Prompt(interactive, "Admin HTTPS port (0 disables)", "0"), allowZero: true);
        var certificatePath = args.Get("admin-cert") ?? Prompt(interactive, "Admin PEM certificate path (blank for none)", string.Empty);
        var privateKeyPath = args.Get("admin-key") ?? Prompt(interactive, "Admin PEM private key path (blank for none)", string.Empty);
        if (httpsPort > 0 && (string.IsNullOrWhiteSpace(certificatePath) || string.IsNullOrWhiteSpace(privateKeyPath)))
            return Fail("HTTPS requires --admin-cert and --admin-key.");
        if (httpPort == 0 && httpsPort == 0) return Fail("At least one admin endpoint must be enabled.");

        var adminName = args.Get("admin") ?? Prompt(interactive, "Initial administrator", "admin");
        var adminPassword = args.Get("admin-password") ?? GenerateSecret(24);
        var jwtKey = GenerateSecret(48);
        // init 会一次性生成配置、保护配置文件、应用迁移并创建初始管理员，适合首次部署。
        var config = CreateConfiguration(
            provider,
            connection,
            bind,
            httpPort,
            httpsPort,
            certificatePath,
            privateKeyPath,
            jwtKey);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(config, JsonOptions));
        ProtectConfigurationFile(path);
        Environment.SetEnvironmentVariable(PortableConfiguration.EnvironmentVariable, path);
        var configuration = LoadConfiguration(path);
        await using var services = BuildServices(configuration);
        await ApplyMigrationsAsync(services);
        var administration = services.GetRequiredService<AdminApplicationService>();
        await administration.CreateAdminAsync(adminName, adminPassword, CancellationToken.None);
        if (args.HasFlag("seed-demo"))
            await DemoData.SeedAsync(services, CancellationToken.None);

        Console.WriteLine($"Configuration created: {path}");
        Console.WriteLine($"Administrator: {adminName}");
        Console.WriteLine($"One-time password: {adminPassword}");
        Console.WriteLine("Save the password now; it is not stored in plaintext.");
        return 0;
    }

    private static async Task<int> DoctorAsync(CliArguments args)
    {
        var path = GetExistingConfigPath(args);
        var configuration = LoadConfiguration(path);
        // doctor 尽量只做验证和探测，不修改数据库或配置文件。
        var errors = ValidateConfiguration(configuration).ToList();
        foreach (var error in errors) Console.WriteLine($"[FAIL] {error}");
        if (errors.Count > 0) return 1;

        var certificates = configuration.GetSection(CertificatesOptions.SectionName).Get<CertificatesOptions>()
            ?? new CertificatesOptions();
        CheckCertificate(certificates.Admin, "Admin");
        var smtpProbes = configuration.GetSection("Smtp:Endpoints").Get<List<EndpointProbe>>() ?? [];
        var imapProbes = configuration.GetSection("Imap:Endpoints").Get<List<EndpointProbe>>() ?? [];
        if (smtpProbes.Any(x => x.Port == 25 && x.Security == ConnectionSecurity.Plain))
            Console.WriteLine("[INFO] SMTP 25 is configured without STARTTLS.");
        Console.WriteLine("[INFO] SMTP/IMAP TLS certificates are managed per domain in the administration site.");

        var adminServer = configuration.GetSection(AdminServerOptions.SectionName).Get<AdminServerOptions>()
            ?? new AdminServerOptions();
        if (adminServer.Http.Enabled) CheckPort(adminServer.BindAddress, adminServer.Http.Port, "Admin HTTP");
        if (adminServer.Https.Enabled) CheckPort(adminServer.BindAddress, adminServer.Https.Port, "Admin HTTPS");
        foreach (var endpoint in configuration.GetSection("Smtp:Endpoints").Get<List<EndpointProbe>>() ?? [])
            CheckPort(endpoint.Address, endpoint.Port, "SMTP");
        foreach (var endpoint in configuration.GetSection("Imap:Endpoints").Get<List<EndpointProbe>>() ?? [])
            CheckPort(endpoint.Address, endpoint.Port, "IMAP");

        await using var services = BuildServices(configuration);
        var factory = services.GetRequiredService<IDbContextFactory<MailDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        if (!await db.Database.CanConnectAsync())
        {
            Console.WriteLine("[FAIL] Database connection failed.");
            return 1;
        }
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToArray();
        Console.WriteLine(pending.Length == 0
            ? "[OK] Database is reachable and schema is current."
            : $"[FAIL] Database has {pending.Length} pending migration(s).");
        var domain = args.Get("domain");
        if (!string.IsNullOrWhiteSpace(domain))
        {
            await PrintDnsDiagnosticsAsync(
                services.GetRequiredService<DnsDiagnosticService>(),
                domain,
                args.Get("selector"),
                CancellationToken.None);
        }

        Console.WriteLine("[OK] Configuration validation completed.");
        return pending.Length == 0 ? 0 : 1;
    }

    private static Task<int> ConfigAsync(CliArguments args)
    {
        if (args.Positionals.ElementAtOrDefault(1) == "admin-path")
            return SetAdminPathAsync(args);
        if (args.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant() != "validate")
            return Task.FromResult(Fail("Usage: mailserver config validate | admin-path <prefix|clear>"));
        var configuration = LoadConfiguration(GetExistingConfigPath(args));
        var errors = ValidateConfiguration(configuration).ToArray();
        if (errors.Length == 0)
        {
            Console.WriteLine("Configuration is valid.");
            return Task.FromResult(0);
        }
        foreach (var error in errors) Console.Error.WriteLine(error);
        return Task.FromResult(1);
    }

    private static async Task<int> SetAdminPathAsync(CliArguments args)
    {
        if (args.Positionals.Count != 3)
            return Fail("Usage: mailserver config admin-path <prefix|clear> [--config path]");
        var prefix = args.Positionals[2] == "clear" ? "" : args.Positionals[2];
        if (!AdminServerOptions.IsValidPathBase(prefix))
            return Fail("Use / followed by letters, digits, underscores or hyphens in each path segment.");

        var path = GetExistingConfigPath(args);
        var root = JsonNode.Parse(await File.ReadAllTextAsync(path),
            new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
        var admin = root["AdminServer"] ??= new JsonObject();
        admin["PathBase"] = prefix;
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".mailserver-{Guid.NewGuid():N}.tmp");
        try
        {
            using (File.Create(temp)) { }
            ProtectConfigurationFile(temp);
            await File.WriteAllTextAsync(temp, root.ToJsonString(JsonOptions));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            File.Replace(temp, path, null);
        }
        finally { File.Delete(temp); }
        Console.WriteLine("Configuration saved. Restart the API or run-all service to apply.");
        return 0;
    }

    private static async Task<int> DatabaseAsync(CliArguments args)
    {
        var action = args.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant();
        var configuration = LoadConfiguration(GetExistingConfigPath(args));
        await using var services = BuildServices(configuration);
        var factory = services.GetRequiredService<IDbContextFactory<MailDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        if (action == "update")
        {
            // 迁移命令显式执行，服务启动阶段只校验 schema，避免生产启动时意外改库。
            await ApplyMigrationsAsync(services);
            Console.WriteLine("Database schema updated.");
            return 0;
        }
        if (action == "status")
        {
            Console.WriteLine($"Provider: {configuration["Database:Provider"]}");
            Console.WriteLine($"Reachable: {await db.Database.CanConnectAsync()}");
            var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
            var pending = (await db.Database.GetPendingMigrationsAsync()).ToArray();
            Console.WriteLine($"Applied migrations: {applied.Length}");
            Console.WriteLine($"Pending migrations: {pending.Length}");
            foreach (var migration in pending) Console.WriteLine($"  {migration}");
            return pending.Length == 0 ? 0 : 2;
        }
        return Fail("Usage: mailserver db status|update");
    }

    private static async Task<int> AdminAsync(CliArguments args)
    {
        var action = args.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant();
        var userName = args.Positionals.ElementAtOrDefault(2)
            ?? throw new ArgumentException("Administrator name is required.");
        var password = args.Get("password") ?? args.Positionals.ElementAtOrDefault(3)
            ?? throw new ArgumentException("Use --password <value>.");
        await using var services = BuildServices(LoadConfiguration(GetExistingConfigPath(args)));
        var administration = services.GetRequiredService<AdminApplicationService>();
        if (action == "create")
        {
            var id = await administration.CreateAdminAsync(userName, password, CancellationToken.None);
            Console.WriteLine($"Administrator created: {id}");
            return 0;
        }
        if (action == "password")
        {
            var factory = services.GetRequiredService<IDbContextFactory<MailDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            var id = await db.AdminUsers.Where(x => x.UserName == userName.ToLowerInvariant())
                .Select(x => (long?)x.Id).SingleOrDefaultAsync()
                ?? throw new KeyNotFoundException("Administrator not found.");
            await administration.ChangeAdminPasswordAsync(
                id,
                null,
                password,
                false,
                "cli",
                CancellationToken.None);
            Console.WriteLine("Administrator password updated.");
            return 0;
        }
        return Fail("Usage: mailserver admin create|password <name> --password <value>");
    }

    private static async Task<int> DomainAsync(CliArguments args)
    {
        if (args.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant() != "add")
            return Fail("Usage: mailserver domain add <domain>");
        var name = args.Positionals.ElementAtOrDefault(2) ?? throw new ArgumentException("Domain is required.");
        await using var services = BuildServices(LoadConfiguration(GetExistingConfigPath(args)));
        var domain = await services.GetRequiredService<AdminApplicationService>()
            .CreateDomainAsync(name, null, null, "cli", CancellationToken.None);
        Console.WriteLine($"Domain created: {domain.Name}");
        return 0;
    }

    private static async Task<int> AccountAsync(CliArguments args)
    {
        var action = args.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant();
        var address = args.Positionals.ElementAtOrDefault(2) ?? throw new ArgumentException("Account address is required.");
        await using var services = BuildServices(LoadConfiguration(GetExistingConfigPath(args)));
        var administration = services.GetRequiredService<AdminApplicationService>();
        if (action == "create")
        {
            var password = args.Get("password") ?? throw new ArgumentException("Use --password <value>.");
            var account = await administration.CreateAccountAsync(address, password, null, "cli", CancellationToken.None);
            Console.WriteLine($"Account created: {account.Address}");
            return 0;
        }
        var accountId = (await administration.GetAccountsAsync(CancellationToken.None))
            .SingleOrDefault(x => x.Address.Equals(address, StringComparison.OrdinalIgnoreCase))?.Id
            ?? throw new KeyNotFoundException("Account not found.");
        switch (action)
        {
            case "password":
                await administration.SetAccountPasswordAsync(
                    accountId,
                    args.Get("password") ?? throw new ArgumentException("Use --password <value>."),
                    "cli",
                    CancellationToken.None);
                break;
            case "enable":
                await administration.UpdateAccountAsync(accountId, true, null, "cli", CancellationToken.None);
                break;
            case "disable":
                await administration.UpdateAccountAsync(accountId, false, null, "cli", CancellationToken.None);
                break;
            default:
                return Fail("Usage: mailserver account create|password|enable|disable <address>");
        }
        Console.WriteLine($"Account updated: {address}");
        return 0;
    }

    private static async Task<int> DemoAsync(CliArguments args)
    {
        if (args.Positionals.Count != 2 || !string.Equals(args.Positionals[1], "seed", StringComparison.OrdinalIgnoreCase))
            return Fail("Usage: mailserver demo seed [--config path]");

        var configuration = LoadConfiguration(GetExistingConfigPath(args));
        if (!string.Equals(configuration["Database:Provider"], "Sqlite", StringComparison.OrdinalIgnoreCase))
            return Fail("Demo data can only be seeded into a SQLite instance.");

        await using var services = BuildServices(configuration);
        await services.VerifyMailDatabaseAsync();
        await DemoData.SeedAsync(services, CancellationToken.None);
        return 0;
    }

    private static async Task<int> RunHostAsync(CliArguments args)
    {
        var host = args.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "all";
        var configPath = GetExistingConfigPath(args);
        var configuration = LoadConfiguration(configPath);
        Environment.SetEnvironmentVariable(PortableConfiguration.EnvironmentVariable, configPath);
        string assemblyName;
        switch (host)
        {
            case "all":
                Environment.SetEnvironmentVariable("RunAll__Enabled", "true");
                assemblyName = "MailServer.Api";
                break;
            case "api":
                Environment.SetEnvironmentVariable("RunAll__Enabled", "false");
                assemblyName = "MailServer.Api";
                break;
            case "smtp":
                assemblyName = "MailServer.Smtp";
                break;
            case "imap":
                assemblyName = "MailServer.Imap";
                break;
            case "worker":
                assemblyName = "MailServer.Worker";
                break;
            default:
                return Fail("Usage: mailserver run all|api|smtp|imap|worker");
        }

        var assembly = Assembly.Load(assemblyName);
        var entryPoint = assembly.EntryPoint ?? throw new InvalidOperationException($"{assemblyName} has no entry point.");
        object? invocation;
        try
        {
            invocation = entryPoint.GetParameters().Length == 0
                ? entryPoint.Invoke(null, null)
                : entryPoint.Invoke(null, [Array.Empty<string>()]);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
        if (invocation is Task task) await task;
        return 0;
    }

    private static async Task<int> RelayAsync(CliArguments args)
    {
        var action = args.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant();
        if (action is not ("pair" or "run" or "reset"))
            return Fail("Usage: mailserver relay pair|run|reset [--config relay.json]");
        var path = Path.GetFullPath(args.Get("config") ?? "relay.json");
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Path.GetDirectoryName(path)!)
            .AddJsonFile(Path.GetFileName(path), optional: true)
            .AddEnvironmentVariables()
            .Build();
        Directory.SetCurrentDirectory(Path.GetDirectoryName(path)!);
        if (action == "reset")
        {
            var root = Path.GetFullPath(configuration["SecurityAssets:RootPath"] ?? "security-assets");
            var binding = Path.Combine(root, "relay", "binding.json");
            if (File.Exists(binding)) File.Delete(binding);
            Console.WriteLine("Relay binding removed. Its identity key was retained.");
            return 0;
        }
        var identity = new RelayIdentity(configuration);
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddMailServerLogging(configuration));
        var node = new RelayNodeService(identity, configuration, loggerFactory.CreateLogger<RelayNodeService>());
        if (action == "run")
        {
            var port = ParsePort(args.Get("port") ?? "18443", allowZero: false);
            var smtpPort = ParsePort(args.Get("smtp-port") ?? "25", allowZero: false);
            using var shutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; shutdown.Cancel(); };
            try { await node.RunAsync(port, smtpPort, shutdown.Token); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            return 0;
        }
        var host = args.Get("host") ?? throw new ArgumentException("--host is required.");
        var pairingPort = ParsePort(args.Get("port") ?? "18444", allowZero: false);
        var id = args.Get("id") ?? throw new ArgumentException("--id is required.");
        var fingerprint = args.Get("fingerprint") ?? throw new ArgumentException("--fingerprint is required.");
        Console.Write("One-time pairing password: ");
        var password = ReadSecret();
        Console.WriteLine();
        await node.PairAsync(host, pairingPort, id, fingerprint, password, CancellationToken.None);
        Console.WriteLine("Relay paired. Start with: mailserver relay run");
        return 0;
    }

    private static string ReadSecret()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? string.Empty;
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) return value.ToString();
            if (key.Key == ConsoleKey.Backspace) { if (value.Length > 0) value.Length--; continue; }
            if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
    }

    private static ServiceProvider BuildServices(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging(logging =>
        {
            logging.AddMailServerLogging(configuration);
        });
        services.AddMailServerInfrastructure(configuration);
        services.AddSingleton(_ => SnowflakeProcess.Acquire(configuration, "cli"));
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MailServer.Domain.SnowflakeGenerator>();
        return provider;
    }

    private static async Task ApplyMigrationsAsync(IServiceProvider services)
    {
        var factory = services.GetRequiredService<IDbContextFactory<MailDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        if (applied.Length > 0 &&
            (!applied.Any(x => x.EndsWith("_InitialSnowflakeMailServer", StringComparison.Ordinal)) ||
             applied.Any(x => !known.Contains(x))))
            throw new InvalidOperationException("This release requires an empty business database. Keep the GUID database intact and configure a new database.");
        var isNewInstallation = applied.Length == 0;
        await db.Database.MigrateAsync();
        if (isNewInstallation)
            await services.GetRequiredService<ResourceSettingsService>().InitializeNewInstallationAsync(CancellationToken.None);
    }

    private static IConfigurationRoot LoadConfiguration(string path)
    {
        Directory.SetCurrentDirectory(Path.GetDirectoryName(path)!);
        return new ConfigurationBuilder()
            .SetBasePath(Path.GetDirectoryName(path)!)
            .AddJsonFile(path, optional: false)
            .AddEnvironmentVariables()
            .Build();
    }

    private static IEnumerable<string> ValidateConfiguration(IConfiguration configuration)
    {
        if (!Enum.TryParse<DatabaseProvider>(configuration["Database:Provider"], true, out _))
            yield return "Database:Provider must be Sqlite or MySql.";
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("MailDatabase")))
            yield return "ConnectionStrings:MailDatabase is required.";
        var admin = configuration.GetSection(AdminServerOptions.SectionName).Get<AdminServerOptions>()
            ?? new AdminServerOptions();
        if (!AdminServerOptions.IsValidPathBase(admin.PathBase))
            yield return "AdminServer:PathBase must be empty or contain slash-prefixed URL-safe segments.";
        if (!admin.Http.Enabled && !admin.Https.Enabled)
            yield return "At least one AdminServer endpoint must be enabled.";
        if (!IPAddress.TryParse(admin.BindAddress, out _))
            yield return "AdminServer:BindAddress must be an IP address.";
        if (admin.Http.Enabled && !IsPort(admin.Http.Port)) yield return "Admin HTTP port is invalid.";
        if (admin.Https.Enabled && !IsPort(admin.Https.Port)) yield return "Admin HTTPS port is invalid.";
        var certificates = configuration.GetSection(CertificatesOptions.SectionName).Get<CertificatesOptions>()
            ?? new CertificatesOptions();
        if (admin.Https.Enabled && !certificates.Admin.IsConfigured)
            yield return "Admin HTTPS requires Certificates:Admin PEM paths.";
        if (string.IsNullOrWhiteSpace(configuration["Jwt:SigningKey"])
            || configuration["Jwt:SigningKey"]!.Length < 32)
            yield return "Jwt:SigningKey must contain at least 32 characters.";
        foreach (var error in ValidateMailboxFolders(
                     configuration.GetSection($"{MailboxDefaultsOptions.SectionName}:Folders").Get<List<string>>() ?? []))
        {
            yield return error;
        }
        var sentCopyGrace = configuration.GetValue<int?>($"{MailRulesOptions.SectionName}:SentCopyGraceSeconds") ?? 60;
        if (sentCopyGrace is < 5 or > 600)
            yield return "MailRules:SentCopyGraceSeconds must be between 5 and 600.";
        var sentCopyDeduplication = configuration.GetValue<int?>($"{MailRulesOptions.SectionName}:SentCopyDeduplicationMinutes") ?? 15;
        if (sentCopyDeduplication is < 1 or > 1440)
            yield return "MailRules:SentCopyDeduplicationMinutes must be between 1 and 1440.";
        var forwarding = configuration.GetSection(ForwardingOptions.SectionName).Get<ForwardingOptions>() ?? new ForwardingOptions();
        if (!string.IsNullOrWhiteSpace(forwarding.SrsSecret) && forwarding.SrsSecret.Length < 32)
            yield return "Forwarding:SrsSecret must contain at least 32 characters when configured.";
        if (forwarding.MaxHops is < 1 or > 20) yield return "Forwarding:MaxHops must be between 1 and 20.";
        if (forwarding.MaxAgeDays is < 1 or > 90) yield return "Forwarding:MaxAgeDays must be between 1 and 90.";
        if (forwarding.MaxTargetsPerRule is < 1 or > 100)
            yield return "Forwarding:MaxTargetsPerRule must be between 1 and 100.";
        foreach (var pair in new[] { ("Admin", certificates.Admin) })
        {
            if (string.IsNullOrWhiteSpace(pair.Item2.CertificatePath)
                != string.IsNullOrWhiteSpace(pair.Item2.PrivateKeyPath))
                yield return $"Certificates:{pair.Item1} requires both certificate and private-key paths.";
        }
        if (configuration.GetSection("Relay").Exists())
            yield return "The legacy Relay configuration section is unsupported. Remove it and configure the paired relay in system settings.";
        foreach (var endpoint in configuration.GetSection("Smtp:Endpoints").Get<List<EndpointProbe>>() ?? [])
        {
            if (!IPAddress.TryParse(endpoint.Address, out _) || !IsPort(endpoint.Port))
                yield return $"Invalid SMTP endpoint {endpoint.Address}:{endpoint.Port}.";
        }
        foreach (var endpoint in configuration.GetSection("Imap:Endpoints").Get<List<EndpointProbe>>() ?? [])
        {
            if (!IPAddress.TryParse(endpoint.Address, out _) || !IsPort(endpoint.Port))
                yield return $"Invalid IMAP endpoint {endpoint.Address}:{endpoint.Port}.";
        }
    }

    private static void CheckCertificate(PemCertificateOptions options, string purpose)
    {
        using var certificate = PemCertificateLoader.LoadOptional(options, purpose);
        Console.WriteLine(certificate is null
            ? $"[INFO] {purpose} certificate is not configured."
            : $"[OK] {purpose} certificate: {certificate.Certificate.Subject}, expires {certificate.Certificate.NotAfter:O}");
    }

    private static void CheckPort(string address, int port, string name)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            Console.WriteLine($"[FAIL] {name}: invalid bind address {address}.");
            return;
        }
        try
        {
            var listener = new TcpListener(ip, port);
            listener.Start();
            listener.Stop();
            Console.WriteLine($"[OK] {name}: {address}:{port} is available.");
        }
        catch (SocketException)
        {
            Console.WriteLine($"[FAIL] {name}: {address}:{port} is already in use or unavailable.");
        }
    }

    private static async Task PrintDnsDiagnosticsAsync(
        DnsDiagnosticService diagnostics,
        string domain,
        string? selector,
        CancellationToken cancellationToken)
    {
        var result = await diagnostics.InspectAsync(domain, selector, cancellationToken);
        Console.WriteLine($"[INFO] DNS diagnostics for {result.Domain}");
        foreach (var mx in result.Mx)
        {
            Console.WriteLine($"[INFO] MX {mx}");
        }

        foreach (var item in result.MxConnectivity)
        {
            Console.WriteLine(item.Success
                ? $"[OK] MX connectivity: {item.Host} {item.AddressFamily} {item.Address}:{item.Port}"
                : $"[FAIL] MX connectivity: {item.Host} {item.AddressFamily} {item.Address}:{item.Port} - {item.Error}");
        }

        foreach (var spf in result.Spf) Console.WriteLine($"[INFO] SPF {spf}");
        foreach (var dmarc in result.Dmarc) Console.WriteLine($"[INFO] DMARC {dmarc}");
        foreach (var dkim in result.Dkim) Console.WriteLine($"[INFO] DKIM {dkim}");
        foreach (var warning in result.Warnings)
        {
            Console.WriteLine($"[WARN] {warning}");
        }
    }

    private static Dictionary<string, object?> CreateConfiguration(
        DatabaseProvider provider,
        string connection,
        string bind,
        int httpPort,
        int httpsPort,
        string certificatePath,
        string privateKeyPath,
        string jwtKey) =>
        new()
        {
            ["Database"] = new { Provider = provider, ContextPoolSize = 32 },
            ["BackgroundServices"] = new { ProcessWakeEnabled = true },
            ["ConnectionStrings"] = new { MailDatabase = connection },
            ["LocalLogs"] = new { Path = "data/logs.db", RetentionDays = 30 },
            ["Snowflake"] = new { MachineId = 0, StateDirectory = "data/snowflake" },
            ["Storage"] = new { RootPath = "data/messages", MaximumMessageBytes = 52_428_800 },
            ["SecurityAssets"] = new { RootPath = "security-assets" },
            ["MailboxDefaults"] = new { Folders = new[] { "INBOX", "Sent", "Drafts", "Trash", "Junk", "Archives" } },
            ["MailRules"] = new { SentCopyGraceSeconds = 60, SentCopyDeduplicationMinutes = 15 },
            ["ConfigurationCache"] = new
            {
                Enabled = true,
                SizeLimitBytes = 4 * 1024 * 1024,
                MaximumEntryBytes = 1024 * 1024,
                VersionPollSeconds = 3,
                AbsoluteRefreshSeconds = 60,
                MaximumConcurrentLoads = 2,
                RuleFallbackBatchSize = 64,
                ProcessStaleSeconds = 90
            },
            ["Forwarding"] = new
            {
                SrsSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                MaxHops = 5,
                MaxAgeDays = 21,
                MaxTargetsPerRule = 20
            },
            ["Plugins"] = new { Path = "plugins" },
            ["Certificates"] = new
            {
                DefaultMailHostName = "mail.localhost",
                Admin = new { CertificatePath = certificatePath, PrivateKeyPath = privateKeyPath, PrivateKeyPassword = "" }
            },
            ["AdminServer"] = new
            {
                BindAddress = bind,
                PathBase = "",
                Http = new { Enabled = httpPort > 0, Port = httpPort == 0 ? 8080 : httpPort },
                Https = new { Enabled = httpsPort > 0, Port = httpsPort == 0 ? 8443 : httpsPort, RedirectHttp = true }
            },
            ["Jwt"] = new { Issuer = "mailserver", Audience = "mailserver-admin", SigningKey = jwtKey, Minutes = 15 },
            ["Smtp"] = new
            {
                HostName = "mail.localhost",
                CommandTimeoutSeconds = 300,
                MaximumRecipients = 100,
                MaximumMessageBytes = 52_428_800,
                Endpoints = new object[]
                {
                    new { Address = "0.0.0.0", Port = 25, Security = ConnectionSecurity.StartTls, RequireAuthentication = false },
                    new { Address = "0.0.0.0", Port = 465, Security = ConnectionSecurity.ImplicitTls, RequireAuthentication = true },
                    new { Address = "0.0.0.0", Port = 587, Security = ConnectionSecurity.StartTls, RequireAuthentication = true }
                }
            },
            ["Imap"] = new
            {
                HostName = "mail.localhost",
                CommandTimeoutSeconds = 1800,
                MaximumAppendBytes = 52_428_800,
                IdlePollSeconds = 15,
                Endpoints = new object[]
                {
                    new { Address = "0.0.0.0", Port = 143, Security = ConnectionSecurity.StartTls },
                    new { Address = "0.0.0.0", Port = 993, Security = ConnectionSecurity.ImplicitTls }
                }
            },
            ["Maintenance"] = new { TaskHistoryRetentionDays = 7 },
            ["Delivery"] = new { BatchSize = 20, LeaseSeconds = 120, MaximumAttempts = 12, PollIntervalSeconds = 5 },
            ["Worker"] = new { HostName = "mail.localhost" },
            ["Logging"] = new
            {
                LogLevel = new Dictionary<string, string>
                {
                    ["Default"] = "Warning",
                    ["MailServer.Api"] = "Warning",
                    ["MailServer.Smtp"] = "Warning",
                    ["MailServer.Imap"] = "Warning",
                    ["MailServer.Worker"] = "Warning",
                    ["MailServer.Infrastructure"] = "Warning",
                    ["Microsoft.Hosting.Lifetime"] = "Warning",
                    ["Microsoft.AspNetCore"] = "Warning",
                    ["Microsoft.EntityFrameworkCore"] = "Warning",
                    ["Microsoft.EntityFrameworkCore.Database.Command"] = "Warning"
                }
            },
            ["MailServerLogging"] = new
            {
                Console = new { Enabled = true, Color = true },
                File = new { Enabled = true, Directory = "logs" },
                TimestampFormat = "yyyy/MM/dd HH:mm:ss"
            }
        };

    private static string GetConfigPath(CliArguments args)
    {
        var path = args.Get("config")
            ?? Environment.GetEnvironmentVariable(PortableConfiguration.EnvironmentVariable)
            ?? Path.Combine(Environment.CurrentDirectory, "mailserver.json");
        return Path.GetFullPath(path);
    }

    private static string GetExistingConfigPath(CliArguments args)
    {
        var path = GetConfigPath(args);
        return File.Exists(path) ? path : throw new FileNotFoundException("Configuration file was not found.", path);
    }

    private static string Prompt(bool interactive, string label, string defaultValue)
    {
        if (!interactive) return defaultValue;
        Console.Write($"{label} [{defaultValue}]: ");
        var value = Console.ReadLine();
        return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();
    }

    private static string PromptConnection(DatabaseProvider provider, bool interactive)
    {
        var defaults = DefaultConnection(provider);
        if (!interactive) return defaults;
        if (provider != DatabaseProvider.MySql) return Prompt(true, "Database connection string", defaults);

        var connection = new MySqlConnectionStringBuilder(defaults);
        connection.Server = Prompt(true, "MySQL 主机", connection.Server);
        while (true)
        {
            var value = Prompt(true, "MySQL 端口", connection.Port.ToString());
            if (int.TryParse(value, out var port) && IsPort(port))
            {
                connection.Port = (uint)port;
                break;
            }
            Console.WriteLine("请输入 1 到 65535 之间的端口号。");
        }
        connection.Database = Prompt(true, "MySQL 数据库名", connection.Database);
        connection.UserID = Prompt(true, "MySQL 用户名", connection.UserID);
        Console.Write("MySQL 密码（输入不回显，空密码直接回车）：");
        var password = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (password.Length > 0) password.Length--;
            }
            else if (!char.IsControl(key.KeyChar)) password.Append(key.KeyChar);
        }
        Console.WriteLine();
        connection.Password = password.ToString();
        return connection.ConnectionString;
    }

    private static string DefaultConnection(DatabaseProvider provider) => provider switch
    {
        DatabaseProvider.Sqlite => "Data Source=data/mailserver.db",
        DatabaseProvider.MySql => "Server=localhost;Port=3306;Database=mailserver;User=mailserver;Password=mailserver",
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private static string GenerateSecret(int bytes) => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(bytes));
    private static int ParsePort(string value, bool allowZero) =>
        int.TryParse(value, out var port) && (allowZero && port == 0 || IsPort(port))
            ? port
            : throw new FormatException($"Invalid port: {value}");
    private static bool IsPort(int port) => port is > 0 and <= 65535;

    private static IEnumerable<string> ValidateMailboxFolders(IEnumerable<string> folders)
    {
        foreach (var folder in folders)
        {
            var value = folder.Trim().Trim('"').Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(value) || value.Contains("..", StringComparison.Ordinal) || value.Length > 255)
            {
                yield return $"MailboxDefaults:Folders contains an invalid mailbox name: '{folder}'.";
            }
        }
    }

    private static void ProtectConfigurationFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return;
        }
        ProtectWindowsFile(path);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ProtectWindowsFile(string path)
    {
        var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User!,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    private static void PrintHelp() =>
        Console.WriteLine(
            """
            MailServer portable CLI

              mailserver --version
              mailserver init [--provider Sqlite|MySql] [--config path] [--seed-demo]
              mailserver doctor [--config path] [--domain example.com] [--selector dkim-selector]
              mailserver config validate
              mailserver config admin-path <prefix|clear> [--config path]
              mailserver db status|update
              mailserver admin create|password <name> --password <value>
              mailserver domain add <domain>
              mailserver account create|password|enable|disable <address> [--password <value>]
              mailserver demo seed [--config path]
              mailserver run all|api|smtp|imap|worker
              mailserver relay pair --host ROOT --port 18444 --id ID --fingerprint SHA256 [--config relay.json]
              mailserver relay run [--port 18443] [--smtp-port 25] [--config relay.json]
              mailserver relay reset [--config relay.json]

            默认配置文件是 ./mailserver.json，可用 --config 或 MAILSERVER_CONFIG 覆盖。
            """);

    private sealed class EndpointProbe
    {
        public string Address { get; set; } = "0.0.0.0";
        public int Port { get; set; }
        public bool ImplicitTls { get; set; }
        public ConnectionSecurity Security { get; set; }
        public bool RequireAuthentication { get; set; }
    }
}

internal sealed class CliArguments
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Positionals { get; } = [];

    public string? Get(string name) => _options.GetValueOrDefault(name);
    public bool HasFlag(string name) => _options.ContainsKey(name);

    public static CliArguments Parse(string[] args)
    {
        var result = new CliArguments();
        for (var index = 0; index < args.Length; index++)
        {
            var value = args[index];
            if (!value.StartsWith("--", StringComparison.Ordinal))
            {
                result.Positionals.Add(value);
                continue;
            }
            var name = value[2..];
            if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                result._options[name] = args[++index];
            }
            else
            {
                result._options[name] = null;
            }
        }
        return result;
    }
}
