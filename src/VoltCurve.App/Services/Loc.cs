using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Windows.ApplicationModel.Resources;

namespace VoltCurve.App.Services;

/// <summary>Looks up localized strings from the .resw files for code-behind text.</summary>
public static class Loc
{
    private static readonly ResourceLoader Loader = new();

    /// <summary>Returns the string for the key, or <c>!key</c> if it is missing.</summary>
    public static string Get(string key)
    {
        try
        {
            var value = Loader.GetString(key);
            return string.IsNullOrEmpty(value) ? "!" + key : value;
        }
        catch (COMException)
        {
            // A missing resource must not take the app down; the visible !key makes it obvious.
            return "!" + key;
        }
    }

    /// <summary>Returns the string for the key formatted with the current culture.</summary>
    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);
}
