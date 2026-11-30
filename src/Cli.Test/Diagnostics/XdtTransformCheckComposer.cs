using System.Diagnostics;
using System.Xml.Linq;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Extensions;

namespace Cli.Test.Diagnostics;

/// <summary>
/// Diagnostic for MS case ADO 73079 (site-extension applicationHost.xdt not applied at worker start).
/// Logs, once per worker process, whether the MAIN site's own applicationhost.config (APP_POOL_CONFIG) contains the
/// host-header rewrite rule from Umbraco.Cloud.Deployment.SiteExtension.Artifacts.Core, and for the first few requests
/// whether IIS actually applied that rule. Read-only, logs only; search the log for "[XdtCheck]".
/// The config content itself is never logged (it may contain secrets) - only booleans, sizes and timestamps.
/// </summary>
public sealed class XdtTransformCheckComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, XdtTransformStartupCheck>();
        builder.Services.AddSingleton<IStartupFilter, XdtTransformRequestCheckStartupFilter>();
    }
}

internal static class XdtCheck
{
    public const string HostRuleName = "Set HOST header based on uc-requested_host header";
}

/// <summary>Check 1: read this worker's own applicationhost.config at startup.</summary>
public sealed class XdtTransformStartupCheck : INotificationAsyncHandler<UmbracoApplicationStartedNotification>
{
    private readonly ILogger<XdtTransformStartupCheck> _logger;

    public XdtTransformStartupCheck(ILogger<XdtTransformStartupCheck> logger) => _logger = logger;

    public Task HandleAsync(UmbracoApplicationStartedNotification notification, CancellationToken cancellationToken)
    {
        try
        {
            Check();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[XdtCheck] startup check failed: {ExceptionType}: {Message}", ex.GetType().Name, ex.Message);
        }

        return Task.CompletedTask;
    }

    private void Check()
    {
        var siteName = Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME");
        var configPath = Environment.GetEnvironmentVariable("APP_POOL_CONFIG");
        var instance = Environment.GetEnvironmentVariable("COMPUTERNAME");
        DateTime? processStartUtc = null;
        try { processStartUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime(); } catch { /* not allowed in some sandboxes */ }

        _logger.LogInformation(
            "[XdtCheck] worker start: site={SiteName} instance={Instance} processStartUtc={ProcessStartUtc:o} APP_POOL_CONFIG={ConfigPath} latestMainTransformLog={TransformLog}",
            siteName, instance, processStartUtc, configPath, LatestTransformLog("MAIN"));

        if (string.IsNullOrEmpty(configPath))
        {
            _logger.LogWarning("[XdtCheck] APP_POOL_CONFIG is not set - not running under IIS on App Service?");
            return;
        }

        // Metadata of the files next to it (names, sizes, timestamps only).
        try
        {
            var dir = new DirectoryInfo(Path.GetDirectoryName(configPath)!);
            var files = dir.GetFiles("applicationhost.config*")
                .Select(f => $"{f.Name}|{f.Length}|{f.LastWriteTimeUtc:yyyy-MM-ddTHH:mm:ssZ}");
            _logger.LogInformation("[XdtCheck] config folder {Folder}: {Files}", dir.FullName, string.Join("; ", files));
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[XdtCheck] cannot list config folder: {ExceptionType}: {Message}", ex.GetType().Name, ex.Message);
        }

        XDocument doc;
        FileInfo info;
        try
        {
            info = new FileInfo(configPath);
            using var stream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            doc = XDocument.Load(stream);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[XdtCheck] cannot read APP_POOL_CONFIG: {ExceptionType}: {Message}", ex.GetType().Name, ex.Message);
            return;
        }

        // The Artifacts.Core transform inserts <location path="%XDT_SITENAME%"> ... <rule name="Set HOST header ...">.
        var siteLocations = doc.Descendants("location")
            .Where(l => string.Equals((string?)l.Attribute("path"), siteName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var ruleInSiteLocation = siteLocations
            .SelectMany(l => l.Descendants("rule"))
            .Any(r => (string?)r.Attribute("name") == XdtCheck.HostRuleName);
        var ruleAnywhere = doc.Descendants("rule").Any(r => (string?)r.Attribute("name") == XdtCheck.HostRuleName);
        var hostVarAllowed = siteLocations
            .SelectMany(l => l.Descendants("allowedServerVariables").Elements("add"))
            .Any(a => (string?)a.Attribute("name") == "HTTP_HOST");

        _logger.LogInformation(
            "[XdtCheck] APP_POOL_CONFIG readable: size={Size} lastWriteUtc={LastWriteUtc:o} siteLocationFound={SiteLocationFound} hostRuleInSiteLocation={RuleInSite} hostRuleAnywhere={RuleAnywhere} httpHostAllowed={HostVarAllowed} => transformApplied={Applied}",
            info.Length, info.LastWriteTimeUtc, siteLocations.Count > 0, ruleInSiteLocation, ruleAnywhere, hostVarAllowed, ruleInSiteLocation && hostVarAllowed);
    }

    private static string? LatestTransformLog(string kind)
    {
        try
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            if (string.IsNullOrEmpty(home))
                return null;

            var dir = new DirectoryInfo(Path.Combine(home, "LogFiles", "Transform"));
            return dir.Exists
                ? dir.GetFiles($"*_{kind}.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.Name
                : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Check 2: for the first requests that carry uc-requested_host, log what IIS handed us. With the rule applied, IIS's
/// HTTP_HOST equals the uc-requested_host value; without it, HTTP_HOST is the site's own *.azurewebsites.net name.
/// Runs after Umbraco.Cloud.Cms's forwarded-headers filter, so Request.Host is already rewritten - hence the IIS
/// server variables and the stashed pre-forwarding host are logged as well.
/// </summary>
public sealed class XdtTransformRequestCheckStartupFilter : IStartupFilter
{
    private const int MaxLoggedRequests = 5;
    private static int _logged;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        var logger = app.ApplicationServices.GetRequiredService<ILogger<XdtTransformRequestCheckStartupFilter>>();
        app.Use(async (context, nextMiddleware) =>
        {
            try
            {
                if (Volatile.Read(ref _logged) < MaxLoggedRequests)
                {
                    var requestedHost = context.Request.Headers["uc-requested_host"].ToString();
                    int n;
                    if (!string.IsNullOrEmpty(requestedHost) && (n = Interlocked.Increment(ref _logged)) <= MaxLoggedRequests)
                    {
                        var iisHttpHost = context.GetServerVariable("HTTP_HOST");
                        logger.LogInformation(
                            "[XdtCheck] request {N}/{Max}: uc-requested_host={RequestedHost} iisHTTP_HOST={IisHttpHost} iisSERVER_NAME={IisServerName} originHostHeader={OriginHost} requestHost={RequestHost} => ruleApplied={RuleApplied}",
                            n, MaxLoggedRequests, requestedHost, iisHttpHost, context.GetServerVariable("SERVER_NAME"),
                            context.Request.Headers["X-Umbraco-Cloud-Origin-Host"].ToString(), context.Request.Host.Value,
                            iisHttpHost is null ? "unknown (no IIS server variables)" : string.Equals(iisHttpHost, requestedHost, StringComparison.OrdinalIgnoreCase).ToString());
                    }
                }
            }
            catch
            {
                // Diagnostics must never affect the request.
            }

            await nextMiddleware();
        });

        next(app);
    };
}
