using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Unison.Studio.Localization;

namespace Unison.Studio.Views;

/// <summary>A number of columns, capped.</summary>
public sealed class AtMost(int most) : IValueConverter
{
    /// <summary>At most two columns.</summary>
    public static AtMost Two { get; } = new(2);

    /// <inheritdoc/>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int count ? Math.Min(count, most) : value;

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>An icon's name, with or without "Icon.", to its shape from the app's resources.</summary>
public sealed class IconConverter : IValueConverter
{
    /// <summary>The one converter.</summary>
    public static IconConverter Instance { get; } = new();

    /// <inheritdoc/>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string name || Application.Current is not { } app)
            return null;
        string key = name.StartsWith("Icon.", StringComparison.Ordinal) ? name : "Icon." + name;
        return app.TryGetResource(key, app.ActualThemeVariant, out object? found) && found is Geometry geometry ? geometry : null;
    }

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Whether a value is the one given as the parameter: for showing the part of a page that is chosen.</summary>
public sealed class Is : IValueConverter
{
    /// <summary>The one converter.</summary>
    public static Is Equal { get; } = new();

    /// <inheritdoc/>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal);

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A number of bytes in words: 512 B, 820 KB, 1.6 MB.</summary>
public sealed class Bytes : IValueConverter
{
    /// <summary>The one converter.</summary>
    public static Bytes Instance { get; } = new();

    /// <inheritdoc/>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is long bytes ? ViewModels.FileSize.Text(bytes) : value;

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>True to bold, false to normal weight.</summary>
public sealed class Bold : IValueConverter
{
    /// <summary>The one converter.</summary>
    public static Bold Instance { get; } = new();

    /// <inheritdoc/>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? FontWeight.SemiBold : FontWeight.Normal;

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>The sidebar button's tooltip.</summary>
public sealed class FoldTip : IValueConverter
{
    /// <summary>The one converter.</summary>
    public static FoldTip Instance { get; } = new();

    /// <inheritdoc/>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? UiText.UnfoldTheSidebar : UiText.FoldTheSidebar;

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A live desktop's height: large when it is the one looked at, small among others.</summary>
public sealed class ScreenHeight : IValueConverter
{
    /// <summary>The one converter.</summary>
    public static ScreenHeight Instance { get; } = new();

    /// <inheritdoc/>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? 540d : 220d;

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>How a connection to a server is secured, as the platform makes it.</summary>
public static class ConnectionTrust
{
    /// <summary>
    /// A browser trusts certificates its own way and reaches a server on its computer without TLS; elsewhere the
    /// Studio checks the server's certificate by its fingerprint.
    /// </summary>
    public static string Text { get; } =
        OperatingSystem.IsBrowser() ? UiText.SecuredAsThePageIsByThe : UiText.EncryptedServerCheckedByItsFingerprint;
}

/// <summary>Simple responsive layout converters for narrow/mobile viewports.</summary>
public sealed class Choose(Func<bool, object> pick) : IValueConverter
{
    /// <summary>Number of summary columns at the current width.</summary>
    public static Choose SummaryColumns { get; } = new(narrow => narrow ? 1 : 3);
    /// <summary>Column occupied by the application selector.</summary>
    public static Choose AppColumn { get; } = new(narrow => narrow ? 0 : 1);
    /// <summary>Row occupied by details in the stacked layout.</summary>
    public static Choose DetailRow { get; } = new(narrow => narrow ? 1 : 0);

    /// <summary>Returns two when the supplied layout condition is true, otherwise one.</summary>
    public static Choose OneOrTwo { get; } = new(two => two ? 2 : 1);

    /// <summary>Returns 3 when narrow (full-width span), else 1.</summary>
    public static Choose OneOrThree { get; } = new(narrow => narrow ? 3 : 1);

    /// <summary>Returns 0 when narrow (full-width start column), else 2.</summary>
    public static Choose ZeroOrTwo { get; } = new(narrow => narrow ? 0 : 2);

    /// <summary>Returns NaN (auto stretch) when narrow, else 340px.</summary>
    public static Choose NaNOr340 { get; } = new(narrow => narrow ? double.NaN : 340d);

    /// <inheritdoc/>
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => pick(value is true);

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Displays localized profile labels while the selector retains the protocol value.</summary>
public sealed class ProfileLabel : IValueConverter
{
    /// <summary>Shared converter for the launch and live quality selectors.</summary>
    public static ProfileLabel Instance { get; } = new();

    /// <inheritdoc/>
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string profile ? UiText.Profile(profile) : value;

    /// <inheritdoc/>
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
