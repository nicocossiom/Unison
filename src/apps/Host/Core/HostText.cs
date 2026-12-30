namespace Unison.Host;

/// <summary>Display text shared by the Windows Forms and Avalonia Hosts.</summary>
internal static class HostText
{
    internal static bool Spanish => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es";

    internal static string Pause => Spanish ? "Pausar" : "Pause";
    internal static string Resume => Spanish ? "Reanudar" : "Resume";
    internal static string StatusAndSettings => Spanish ? "Estado y configuración" : "Status and settings";
    internal static string DisconnectAll => Spanish ? "Desconectar a todos" : "Disconnect all";
    internal static string Exit => Spanish ? "Salir" : "Exit";
    internal static string Paused => Spanish ? "En pausa" : "Paused";
    internal static string InUse => Spanish ? "En uso" : "In use";
    internal static string Ready => Spanish ? "Listo" : "Ready";
    internal static string Allow => Spanish ? "Permitir" : "Allow";
    internal static string Deny => Spanish ? "Denegar" : "Deny";
    internal static string LocalDriversOnlyNoSharedKey => Spanish ? "Solo se permiten conexiones locales (sin clave compartida)" : "Local drivers only (no shared key)";
    internal static string SharedKeyRequired => Spanish ? "Se necesita una clave compartida" : "Shared key required";
    internal static string OpenLog => Spanish ? "Abrir registro" : "Open log";
    internal static string OpenFilesFolder => Spanish ? "Abrir carpeta de archivos" : "Open files folder";
    internal static string Restart => Spanish ? "Reiniciar" : "Restart";
    internal static string RestartAsAdministrator => Spanish ? "Reiniciar como administrador" : "Restart as administrator";
    internal static string RunningAsAdministrator => Spanish ? "En ejecución como administrador" : "Running as administrator";
    internal static string Status => Spanish ? "Estado" : "Status";
    internal static string Connect => Spanish ? "Conectar" : "Connect";
    internal static string Settings => Spanish ? "Configuración" : "Settings";
    internal static string SettingsAreManagedByTheCaller => Spanish ? "El programa que inició el Host gestiona la configuración." : "Settings are managed by the caller.";
    internal static string ExitHost => Spanish ? "Salir del Host" : "Exit Host";
    internal static string ClipboardUnavailable => Spanish ? "Portapapeles no disponible." : "Clipboard unavailable.";
    internal static string Copied => Spanish ? "Copiado." : "Copied.";
    internal static string CopyAddress => Spanish ? "Copiar dirección" : "Copy address";
    internal static string CertificateFingerprint => Spanish ? "Huella del certificado" : "Certificate fingerprint";
    internal static string ConnectionInfoIncludesTheSharedKeyShare => Spanish ? "Los datos de conexión incluyen la clave compartida. Compártelos solo con usuarios de confianza." : "Connection info includes the shared key. Share only with trusted users.";
    internal static string CopyConnectionInfo => Spanish ? "Copiar datos de conexión" : "Copy connection info";
    internal static string ExportConnectionFile => Spanish ? "Exportar archivo de conexión" : "Export connection file";
    internal static string ConnectionFileExported => Spanish ? "Archivo de conexión exportado." : "Connection file exported.";
    internal static string RestartCancelledOrUnavailable => Spanish ? "Se ha cancelado el reinicio o no se ha podido reiniciar el Host." : "Restart cancelled or unavailable.";
    internal static string EmptyAllowsLocalConnectionsOnly => Spanish ? "Sin clave, solo se permite el acceso local" : "Empty allows local connections only";
    internal static string ShowKey => Spanish ? "Mostrar clave" : "Show key";
    internal static string Browse => Spanish ? "Examinar" : "Browse";
    internal static string HostFilesFolder => Spanish ? "Carpeta de archivos del Host" : "Host files folder";
    internal static string RequireApprovalForRemoteConnections => Spanish ? "Pedir permiso para las conexiones remotas" : "Require approval for remote connections";
    internal static string Port => Spanish ? "Puerto" : "Port";
    internal static string SharedKey => Spanish ? "Clave compartida" : "Shared key";
    internal static string FilesFolder => Spanish ? "Carpeta de archivos" : "Files folder";
    internal static string VideoEncodingGpu => Spanish ? "GPU para codificar vídeo" : "Video encoding GPU";
    internal static string StartAtSignIn => Spanish ? "Abrir al iniciar sesión" : "Start at sign-in";
    internal static string EnterAPortBetween1And65535 => Spanish ? "Introduce un puerto entre 1 y 65535." : "Enter a port between 1 and 65535.";
    internal static string ApprovalUpdatedRestartToApplyOtherSettings => Spanish ? "Se han actualizado los permisos de conexión. Reinicia el Host para aplicar los demás cambios." : "Approval updated. Restart to apply other settings.";
    internal static string Save => Spanish ? "Guardar" : "Save";
    internal static string SaveAndRestart => Spanish ? "Guardar y reiniciar" : "Save and restart";
    internal static string PausedLabel => Spanish ? "en pausa" : "paused";
    internal static string InUseLabel => Spanish ? "en uso" : "in use";
    internal static string Idle => Spanish ? "inactivo" : "idle";
    internal static string PausedNoNewDriversOrLaunches => Spanish ? "En pausa. No se admiten nuevas conexiones de control ni lanzamientos." : "Paused: no new drivers or launches";
    internal static string ReadyForDrivers => Spanish ? "Listo para recibir conexiones" : "Ready for drivers";

    /// <summary>Formats the connection type without changing the value tracked by the Host.</summary>
    /// <param name="kind">Connection type provided by the Host server.</param>
    /// <returns>The localized name, or the original value for unknown types.</returns>
    internal static string ConnectionType(string kind) => !Spanish ? kind : kind switch
    {
        "Driver" => "Control",
        "Viewer" => "Visualización",
        "Relay" => "Conexión a la aplicación",
        _ => kind,
    };

    internal static string Label1ConnectionToAnApp => Spanish ? "1 conexión a una aplicación" : "1 connection to an app";
    internal static string Label1AppWithAnEndpoint => Spanish ? "1 aplicación con endpoint" : "1 app with an endpoint";
    internal static string NoKeyDriversOfThisComputerOnly => Spanish ? "Sin clave. Solo se admiten conexiones locales" : "No key: drivers of this computer only";
    internal static string RequireApprovalToConnect => Spanish ? "Pedir permiso para conectarse" : "Require approval to connect";
    internal static string SettingsPrompt => Spanish ? "Configuración…" : "Settings…";
    internal static string OpenTheLog => Spanish ? "Abrir registro" : "Open the log";
    internal static string OpenTheFilesFolder => Spanish ? "Abrir carpeta de archivos" : "Open the files folder";
    internal static string ExportConnectionFilePrompt => Spanish ? "Exportar archivo de conexión…" : "Export connection file…";
    internal static string CopyAnAddress => Spanish ? "Copiar dirección" : "Copy an address";
    internal static string Quit => Spanish ? "Salir" : "Quit";
    internal static string ThisComputer => Spanish ? "este equipo" : "this computer";
    internal static string RequireApprovalToConnectOn => Spanish ? "Se requiere permiso para conectarse" : "Require approval to connect: on";
    internal static string RequireApprovalToConnectOff => Spanish ? "Se puede conectar sin pedir permiso" : "Require approval to connect: off";
    internal static string Start => Spanish ? "Iniciar" : "Start";
    internal static string ForDriversOfThisComputerOnlyNo => Spanish ? "solo admite conexiones locales (sin clave)" : "for drivers of this computer only (no key)";
    internal static string ForDriversWithTheKey => Spanish ? "requiere una clave de conexión" : "for drivers with the key";
    internal static string CtrlCStopsIt => Spanish ? "Ctrl+C para detenerlo." : "Ctrl+C stops it.";
    internal static string RequireApprovalBeforeRemoteComputersConnect => Spanish ? "Pedir permiso antes de aceptar conexiones remotas" : "Require approval before remote computers connect";
    internal static string Show => Spanish ? "Mostrar" : "Show";
    internal static string LabKey => Spanish ? "Clave del laboratorio" : "Lab key";
    internal static string EmptyDriversOfThisComputerOnly => Spanish ? "Sin clave, solo se admiten conexiones locales." : "Empty: drivers of this computer only.";
    internal static string Cancel => Spanish ? "Cancelar" : "Cancel";
    internal static string Copy => Spanish ? "Copiar " : "Copy ";
    internal static string CopyLabel => Spanish ? "Copiar" : "Copy";
    internal static string OtherAddresses => Spanish ? "Otras direcciones" : "Other addresses";
    internal static string CopyJsonConnectionInfoToClipboard => Spanish ? "Copiar datos de conexión en formato JSON" : "Copy JSON connection info to clipboard";
    internal static string ExportFilePrompt => Spanish ? "Exportar archivo…" : "Export file…";
    internal static string ExportUnisonhostJsonFile => Spanish ? "Exportar archivo .unisonhost.json" : "Export .unisonhost.json file";
    internal static string Connected => Spanish ? "Conectado" : "Connected";
    internal static string Log => Spanish ? "Registro" : "Log";
    internal static string Files => Spanish ? "Archivos" : "Files";
    internal static string QuitTheHost => Spanish ? "Salir del Host" : "Quit the host";
    internal static string CopiedLabel => Spanish ? "Copiado" : "Copied";
    internal static string NoDrawingSurface => Spanish ? "No hay superficie de dibujo." : "No drawing surface.";
    internal static string Press => Spanish ? "Pulsar" : "Press";
    internal static string TurnOff => Spanish ? "Desactivar" : "Turn off";
    internal static string TurnOn => Spanish ? "Activar" : "Turn on";
    internal static string UnisonAutomationHostMenu => Spanish ? "Menú de Unison Host" : "Unison Host menu";
}
