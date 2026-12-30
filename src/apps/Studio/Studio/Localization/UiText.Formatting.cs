namespace Unison.Studio.Localization;

internal static partial class UiText
{
    public static string SkipFormat => Spanish ? "Omitir: {0}" : "Skip: {0}";
    public static string ChoiceFormat => Spanish ? "Valores posibles: {0}" : "one of {0}";
    public static string ConnectFormat => Spanish ? "Conectar con {0}" : "Connect to {0}";
    public static string OnFormat => Spanish ? "En {0}" : "On {0}";
    public static string VersionFormat => Spanish ? "Versión {0}" : "Version {0}";
    public static string AddFormat => Spanish ? "Añadir {0}" : "Add {0}";
    public static string CapacityFormat => Spanish ? "{0:0}% ocupado" : "{0:0}% full";
    public static string ServerFormat => Spanish ? "Servidor · {0}" : "Server · {0}";
    public static string RemoveFormat => Spanish ? "Vuelve a pulsar el icono de la papelera para eliminar a {0}." : "Press the bin again to remove {0}.";
    public static string PasswordFormat => Spanish ? "Nueva contraseña de {0}" : "New password for {0}";
    public static string ReservedFormat => Spanish ? "en uso por {0}" : "in use by {0}";
    public static string MaxFormat => Spanish ? "máx. {0}" : "max {0}";
    public static string ParametersFormat => Spanish ? "Parámetros personalizados · {0}" : "Custom parameters · {0}";

    /// <summary>Localizes known run states without changing protocol or filter values.</summary>
    /// <param name="value">The state reported by the server.</param>
    /// <returns>The display label, preserving unknown states verbatim.</returns>
    internal static string State(string value) => !Spanish ? value : value switch
    {
        "Passed" => "Superada",
        "Failed" => "Fallida",
        "NotRun" => "Sin ejecutar",
        "Skipped" => "Omitida",
        "Pending" => "Pendiente",
        "Cancelled" => "Cancelada",
        "Running" => "En curso",
        "Queued" => "En cola",
        "Preparing" => "En preparación",
        "Interrupted" => "Interrumpida",
        "Stopped" => "Detenida",
        _ => value,
    };

    /// <summary>Translates a quality label while preserving the name sent to the Host.</summary>
    /// <param name="profile">The video profile identifier.</param>
    /// <returns>The profile label in the current UI language.</returns>
    internal static string Profile(string profile) => !Spanish ? profile : profile switch
    {
        "Compact" => "Compacta",
        "Balanced" => "Equilibrada",
        "Smooth" => "Fluida",
        "Detailed" => "Detallada",
        "Custom" => "Personalizada",
        _ => profile,
    };

    [System.Text.RegularExpressions.GeneratedRegex(@"\A([0-9]+) tests, ([0-9]+) failed, exit code (-?[0-9]+)\z")]
    private static partial System.Text.RegularExpressions.Regex ExitSummary();

    /// <summary>Recognizes the Server's standard end-of-run message.</summary>
    /// <param name="message">The original run message.</param>
    /// <returns>Localized counts and exit code, or the unchanged diagnostic.</returns>
    internal static string? RunMessage(string? message)
    {
        if (!Spanish || message == null || ExitSummary().Match(message) is not { Success: true } match)
            return message;
        return $"Pruebas: {match.Groups[1].Value}, fallidas: {match.Groups[2].Value}, código de salida: {match.Groups[3].Value}";
    }
}
