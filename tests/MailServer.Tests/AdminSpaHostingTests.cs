using MailServer.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Text.RegularExpressions;
using Xunit;

namespace MailServer.Tests;

public sealed class AdminSpaHostingTests
{
    [Theory]
    [InlineData("admin")]
    [InlineData("v2")]
    public void ApiAssembly_EmbedsAdminIndexAndReferencedAssets(string entry)
    {
        var prefix = $"MailServer.Api.StaticWebAssets/wwwroot/{entry}/";
        var assembly = typeof(StaticWebAssetExtraction).Assembly;
        var resources = assembly.GetManifestResourceNames()
            .Select(name => name.Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains(prefix + "index.html", resources);

        using var stream = assembly.GetManifestResourceStream(prefix + "index.html");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd();
        var assets = Regex.Matches(html, "(?:src|href)=[\"'](?<path>\\./assets/[^\"']+)[\"']")
            .Select(match => match.Groups["path"].Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(assets);
        Assert.All(assets, path => Assert.Contains(prefix + path[2..], resources));
    }

    [Fact]
    public void ValidateAdminBundle_AcceptsCompleteBundle()
    {
        using var bundle = AdminBundle.Create();

        StaticWebAssetExtraction.ValidateAdminBundle(bundle.WebRoot);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("v2")]
    public void ValidateAdminBundle_ReportsMissingReferencedAssets(string entry)
    {
        using var bundle = AdminBundle.Create(missingAssets: entry);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            StaticWebAssetExtraction.ValidateAdminBundle(bundle.WebRoot));

        Assert.Contains(Path.Combine(bundle.WebRoot, entry), exception.Message, StringComparison.Ordinal);
        Assert.Contains("./assets/app.js", exception.Message, StringComparison.Ordinal);
        Assert.Contains("./assets/app.css", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("v2")]
    public void ValidateAdminBundle_ReportsMissingIndex(string entry)
    {
        using var bundle = AdminBundle.Create(missingIndex: entry);
        var error = Assert.Throws<InvalidOperationException>(() =>
            StaticWebAssetExtraction.ValidateAdminBundle(bundle.WebRoot));
        Assert.Contains(Path.Combine(bundle.WebRoot, entry, "index.html"), error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/ops/test")]
    public async Task AdminSpaFallback_Returns404ForMissingFilesAndHtmlForClientRoutes(string prefix)
    {
        using var bundle = AdminBundle.Create();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Configuration["AdminServer:PathBase"] = prefix;
        await using var app = builder.Build();
        app.Environment.WebRootPath = bundle.WebRoot;
        app.Environment.WebRootFileProvider = new PhysicalFileProvider(bundle.WebRoot);
        app.UseAdminPathBase();
        app.UseAdminStaticFiles();
        app.UseRouting();
        AdminWebHosting.MapAdminSpaFallback(app);
        await app.StartAsync();

        var addresses = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = Assert.Single(addresses!);
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        foreach (var entry in new[] { "admin", "v2" })
        {
            var path = $"{prefix}/{entry}";
            using var script = await client.GetAsync(path + "/assets/app.js");
            Assert.Equal(System.Net.HttpStatusCode.OK, script.StatusCode);
            Assert.Equal("text/javascript", script.Content.Headers.ContentType?.MediaType);
            Assert.Contains(entry, await script.Content.ReadAsStringAsync());
            using var missing = await client.GetAsync(path + "/assets/missing.js");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);

            foreach (var suffix in new[] { "", "/", "/index.html", "/login", "/domains/example.test", "/delivery?tab=history" })
            {
                using var page = await client.GetAsync(path + suffix);
                Assert.Equal(System.Net.HttpStatusCode.OK, page.StatusCode);
                Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
                Assert.Contains($"<base href=\"{path}/\"", await page.Content.ReadAsStringAsync());
            }
            if (prefix.Length == 0) continue;
            foreach (var wrong in new[] { $"/{entry}/assets/app.js", $"/{entry}/login", $"{prefix}x/{entry}/login" })
            {
                using var response = await client.GetAsync(wrong);
                Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
            }
        }
        await app.StopAsync();
    }

    private sealed class AdminBundle : IDisposable
    {
        private AdminBundle(string webRoot) => WebRoot = webRoot;

        public string WebRoot { get; }

        public static AdminBundle Create(string? missingAssets = null, string? missingIndex = null)
        {
            var webRoot = Path.Combine(Path.GetTempPath(), $"mailserver-admin-bundle-{MailServer.Domain.SnowflakeIds.NewId()}", "wwwroot");
            foreach (var entry in new[] { "admin", "v2" })
            {
                var root = Path.Combine(webRoot, entry);
                var assets = Path.Combine(root, "assets");
                Directory.CreateDirectory(assets);
                if (entry != missingIndex)
                {
                    File.WriteAllText(Path.Combine(root, "index.html"),
                        $"""
                        <!doctype html>
                        <base href="/{entry}/" />
                        <script type="module" src="./assets/app.js"></script>
                        <link rel="stylesheet" href="./assets/app.css">
                        """);
                }
                if (entry == missingAssets) continue;
                File.WriteAllText(Path.Combine(assets, "app.js"), $"export default '{entry}';");
                File.WriteAllText(Path.Combine(assets, "app.css"), "body {}");
            }

            return new AdminBundle(webRoot);
        }

        public void Dispose()
        {
            var root = Directory.GetParent(WebRoot)?.FullName;
            if (root is not null && Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
