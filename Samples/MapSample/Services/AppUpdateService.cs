using Microsoft.UI.Xaml;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Windows.ApplicationModel;
using Windows.Data.Xml.Dom;
using Windows.Storage;
using Windows.UI.Notifications;

namespace MapSample.Services;

internal static class AppUpdateService
{
    private const string LastVersionKey = "LastRunPackageVersion";
    private const string Releases = "https://github.com/dotMorten/WinUIEx.Maps/releases";

    internal static async Task CheckAsync(Window window)
    {
        using var lifetime = new CancellationTokenSource();
        void OnClosed(object sender, WindowEventArgs args) => lifetime.Cancel();
        window.Closed += OnClosed;
        try
        {
            var package = Package.Current;
            if (package.IsDevelopmentMode || package.GetAppInstallerInfo() is null)
                return;

            var version = package.Id.Version;
            var current = new Version(version.Major, version.Minor, version.Build, version.Revision);
            var settings = ApplicationData.Current.LocalSettings.Values;
            settings.TryGetValue(LastVersionKey, out var previous);
            settings[LastVersionKey] = current.ToString();
            if (Version.TryParse(previous as string, out var last) && current > last)
            {
                Show("installed", "MapSample updated", $"Version {current.ToString(3)} is now installed.",
                    $"{Releases}/tag/MapSample%2Fv{current.ToString(3)}");
            }

            var update = await package.CheckUpdateAvailabilityAsync().AsTask(lifetime.Token);
            if (!lifetime.IsCancellationRequested &&
                update.Availability is PackageUpdateAvailability.Available or PackageUpdateAvailability.Required)
            {
                Show("available", update.Availability == PackageUpdateAvailability.Required
                    ? "MapSample update required" : "MapSample update available",
                    "Close and reopen MapSample to let Windows App Installer apply the update.", Releases);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            // A feed or notification failure must never prevent the sample from opening.
            System.Diagnostics.Trace.TraceWarning($"MapSample update check failed: {error.GetType().Name}");
        }
        finally
        {
            window.Closed -= OnClosed;
        }
    }

    private static void Show(string tag, string title, string message, string uri)
    {
        var toast = new XElement("toast", new XAttribute("activationType", "protocol"),
            new XAttribute("launch", uri),
            new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("text", title), new XElement("text", message))));
        var xml = new XmlDocument();
        xml.LoadXml(toast.ToString(SaveOptions.DisableFormatting));
        var notifier = ToastNotificationManager.CreateToastNotifier($"{Package.Current.Id.FamilyName}!App");
        notifier.Show(new ToastNotification(xml)
        {
            Tag = tag,
            Group = "app-updates",
            ExpirationTime = DateTimeOffset.Now.AddDays(1),
        });
    }
}
