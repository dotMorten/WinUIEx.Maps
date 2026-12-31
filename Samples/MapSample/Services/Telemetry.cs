#if MAPSAMPLE_TELEMETRY
using Microsoft.UI.Xaml;
using Sentry;
using Sentry.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Windows.ApplicationModel;
using Windows.Globalization;
using Windows.Storage;

namespace MapSample.Services;

internal static class Telemetry
{
    private const string Setting = "CrashReportingEnabled";
    private const string SampleViews = "mapsample.sample.views";
    private static IDisposable? _sdk;
    private static int _reporting;
    private static string? _dsn;
    private static bool? _enabled;

    internal static bool IsAvailable => _dsn != null;
    internal static bool NeedsConsent => IsAvailable && _enabled is null;

    internal static bool Enabled
    {
        get => _enabled is true;
        set
        {
            ApplicationData.Current.LocalSettings.Values[Setting] = value;
            _enabled = value;
            Configure(value);
        }
    }

    internal static void Initialize(Application app)
    {
        if (Package.Current.IsDevelopmentMode)
            return;

        _dsn = typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "MapSampleSentryDsn")?.Value;
        if (ApplicationData.Current.LocalSettings.Values.TryGetValue(Setting, out var saved) && saved is bool choice)
            _enabled = choice;
        else if (!RequiresConsent(GetRegion()))
            _enabled = true;

        Configure(Enabled);
        app.UnhandledException += (_, args) =>
        {
            if (!args.Handled)
                Report(args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.IsTerminating && args.ExceptionObject is Exception error)
                Report(error);
        };
    }

    private static string? GetRegion()
    {
        try { return new GeographicRegion().CodeThreeLetter; }
        catch (Exception) { return null; }
    }

    // Match microsoft/ai-dev-gallery's AIDevGallery/Telemetry/PrivacyConsentHelpers.cs.
    private static bool RequiresConsent(string? region) =>
        region is not { Length: 3 } || !region.All(char.IsAsciiLetter) || region.ToUpperInvariant() is
            "ZZZ" or "AUT" or "BEL" or "BGR" or "BRA" or "CAN" or "HRV" or "CYP" or
            "CZE" or "DNK" or "EST" or "FIN" or "FRA" or "DEU" or "GRC" or "HUN" or
            "ISL" or "IRL" or "ITA" or "KOR" or "LVA" or "LIE" or "LTU" or "LUX" or
            "MLT" or "NLD" or "NOR" or "POL" or "PRT" or "ROU" or "SVK" or "SVN" or
            "ESP" or "SWE" or "CHE" or "GBR";

    private static void Configure(bool enabled)
    {
        try
        {
            Interlocked.Exchange(ref _sdk, null)?.Dispose();
            if (!enabled || !IsAvailable)
                return;

            var version = Package.Current.Id.Version;
            string release = $"MapSample@{version.Major}.{version.Minor}.{version.Build}";
            _sdk = SentrySdk.Init(options =>
            {
                options.Dsn = _dsn;
                options.Release = release;
                options.Environment = "production";
                options.AutoSessionTracking = false;
                options.SendDefaultPii = false;
                options.MaxBreadcrumbs = 0;
                options.DisableAppDomainUnhandledExceptionCapture();
                options.DisableWinUiUnhandledExceptionIntegration();
                options.DisableUnobservedTaskExceptionCapture();
                options.DisableDiagnosticSourceIntegration();
                options.DisableSystemDiagnosticsMetricsIntegration();
                options.SetBeforeSendMetric(metric => metric.Name == SampleViews ? metric : null);
                options.SetBeforeSend(e => Sanitize(e, release));
            });
        }
        catch (Exception)
        {
            // Reporting must never prevent startup or changing the preference.
        }
    }

    internal static void SampleViewed(string tag)
    {
        if (_sdk == null)
            return;

        try
        {
            SentrySdk.Metrics.EmitCounter(SampleViews, 1,
                new Dictionary<string, object> { ["sample"] = tag });
        }
        catch (Exception)
        {
            // A telemetry failure must not interrupt navigation.
        }
    }

    // Only copy code identifiers. Exception text and SDK context can contain map URLs or user data.
    private static SentryEvent? Sanitize(SentryEvent source, string release)
    {
        if (source.Exception == null)
            return null;

        return new SentryEvent
        {
            Level = SentryLevel.Fatal,
            Release = release,
            Environment = "production",
            SentryExceptions = source.SentryExceptions?.Select(error =>
            {
                var stack = new SentryStackTrace();
                if (error.Stacktrace != null)
                {
                    foreach (var frame in error.Stacktrace.Frames)
                        stack.Frames.Add(new SentryStackFrame { Function = frame.Function, Module = frame.Module });
                }
                return new SentryException { Type = error.Type, Stacktrace = stack };
            }).ToArray(),
        };
    }

    private static void Report(Exception error)
    {
        if (_sdk == null || Interlocked.Exchange(ref _reporting, 1) != 0)
            return;

        try
        {
            SentrySdk.CaptureException(error);
            SentrySdk.Flush(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // Preserve the original unhandled exception.
        }
    }
}
#endif
