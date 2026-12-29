using System.Text;
using Windows.ApplicationModel;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace WinUIEx.Maps.Rendering;

internal static class MapUserAgent
{
    private const string Product = "WinUIEx.Maps/1.0";
    internal static string Default { get; } = Create();

    private static string Create()
    {
        uint length = 0;
        if (PInvoke.GetCurrentPackageFullName(ref length, default) != WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER)
            return Product;

        var package = Package.Current;
        var id = package.Id;
        return Format(package.DisplayName, id.Name, id.Version);
    }

    private static string Format(string displayName, string identityName, PackageVersion version)
    {
        // HTTP product names are ASCII tokens, unlike localized package display names.
        var name = new StringBuilder();
        bool separator = false;
        foreach (char c in displayName)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            {
                if (separator && name.Length > 0)
                    name.Append('-');
                name.Append(c);
                separator = false;
            }
            else
                separator = true;
        }
        string app = name.Length == 0 ? identityName : name.ToString();
        return FormattableString.Invariant($"{Product} {app}/{version.Major}.{version.Minor}");
    }
}
