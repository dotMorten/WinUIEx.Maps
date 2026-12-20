using System.Globalization;
using Microsoft.Windows.ApplicationModel.Resources;

namespace WinUIEx.Maps.Localization;

internal static class MapControlResources
{
    private static readonly ResourceMap Resources =
        new ResourceManager().MainResourceMap.GetSubtree("WinUIEx.Maps/Resources");

    internal static string GetString(string resourceId) =>
        Resources.GetValue(resourceId).ValueAsString;

    internal static string Format(string resourceId, params object[] arguments) =>
        string.Format(
            CultureInfo.CurrentCulture,
            GetString(resourceId),
            arguments);
}
