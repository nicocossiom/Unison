using System.Text.Json;
using System.Text.Json.Nodes;

namespace Unison.Server;

/// <summary>
/// What <c>server.json</c> may hold, as a JSON Schema that clients build their settings forms and editor from: each
/// option's type, title, description and default, and the group it is shown in.
/// </summary>
public static class ConfigSchema
{
    /// <summary>The group of the server's own options.</summary>
    public const string General = "General";

    /// <summary>The group of who may connect and how.</summary>
    public const string Security = "Network and security";

    /// <summary>The group of the computers runs use.</summary>
    public const string Computers = "Computers";

    /// <summary>The group of the virtual machine pools.</summary>
    public const string Machines = "Virtual machines";

    /// <summary>The group of the apps copied to computers.</summary>
    public const string Apps = "Apps";

    /// <summary>The group of the notifications pushed to people's devices.</summary>
    public const string Notifications = "Notifications";

    /// <summary>The schema, as JSON.</summary>
    public static string Json { get; } = Build().ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    private static JsonObject Build() =>
        new()
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = "Server configuration",
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("port"),
            ["properties"] = new JsonObject
            {
                ["name"] = Text(
                    General,
                    "Name",
                    "The name people know the server by: shown in the Studio and announced on the network. When empty: its computer's name, or This computer for a local server."
                ),
                ["videoSessions"] = Number(General, "Preview sessions", "Maximum shared reduced streams. Zero disables transcoding.", 0, 8, 0, restart: true),
                ["videoIdleSeconds"] = Number(General, "Preview idle time", "Seconds to keep an idle worker. Zero also disables prewarming.", 0, 600, 30, restart: true),
                ["videoAdapter"] = Text(General, "Preview GPU", "Leave blank for automatic selection. Use 00000000 for default Media Foundation hardware or eight hexadecimal PCI vendor and device digits.", restart: true),
                ["port"] = Number(
                    General,
                    "Port",
                    $"The port it listens on. 0 for the usual one ({AutomationServer.DefaultPort}); a local server takes any unused one.",
                    0,
                    65535,
                    0,
                    restart: true
                ),
                ["listen"] = Text(
                    Security,
                    "Address",
                    "The address it listens on: every address of its computer when empty, 127.0.0.1 for its own computer only.",
                    shared: true,
                    restart: true
                ),
                ["certificate"] = Text(
                    Security,
                    "Certificate",
                    "A certificate file (PFX) from an authority the clients trust, its password in UNISON_CERTIFICATE_PASSWORD. Needed for the Studio in a browser. The server makes its own when empty: Studios then check its fingerprint.",
                    shared: true,
                    restart: true,
                    path: true
                ),
                ["guests"] = Switch(
                    Security,
                    "Guests watch without signing in",
                    "Off: everyone signs in, and only the people added to the server see anything.",
                    false,
                    shared: true,
                    warning: "Anyone who can reach the server will see its runs, results, files and the desktops of its computers, without a name or password. Nobody is told who is watching. Keep it off unless the network is closed to the people who should see the tests.",
                    warnWhen: true
                ),
                ["announce"] = Switch(
                    Security,
                    "Announce on the local network",
                    "Studios on the same network list the server, with its name and certificate fingerprint, so people find it without typing its address.",
                    true,
                    shared: true
                ),
                ["thisComputer"] = Switch(
                        Computers,
                        "Runs may use the server's own desktop",
                        "Apps under test then open on the desktop of the computer the server runs on, with no virtual machine to start. On for a local server, off for a shared one, unless set.",
                        false
                    )
                    .With("x-localDefault", true),
                ["computers"] = new JsonObject
                {
                    ["type"] = new JsonArray("array", "null"),
                    ["title"] = "Connected computers",
                    ["description"] = "Computers the server prepares over SSH for runs. Added and checked on the Computers page.",
                    ["x-category"] = Computers,
                    // Managed on the Computers page; the settings forms leave it out, the JSON view still shows it.
                    ["x-hidden"] = true,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["title"] = "Computer",
                        ["additionalProperties"] = false,
                        ["required"] = new JsonArray("name"),
                        ["properties"] = new JsonObject
                        {
                            ["name"] = Text(
                                null,
                                "Name",
                                "How setups and people name it; its SSH name too when it has no address.",
                                required: true
                            ),
                            ["address"] = Text(null, "Address", "Its address or host name. Its name when empty."),
                            ["user"] = Text(null, "SSH user", "Who SSH signs in as; signed in on its desktop for runs."),
                            ["port"] = new JsonObject
                            {
                                ["type"] = new JsonArray("integer", "null"),
                                ["title"] = "SSH port",
                                ["description"] = "22 when empty.",
                                ["minimum"] = 1,
                                ["maximum"] = 65535,
                            },
                            ["keyFile"] = Text(
                                null,
                                "Key file",
                                "The private key to sign in with. The server's user's own SSH keys when empty.",
                                path: true
                            ),
                            ["directHost"] = Switch(
                                null,
                                "Installed host (no SSH)",
                                "Connect directly to the installed host over TLS without SSH.",
                                false
                            ),
                            ["hostKey"] = Text(null, "Host key", "The key of the installed host. The server's lab key when empty."),
                            ["hostFingerprint"] = Text(
                                null,
                                "Host fingerprint",
                                "The SHA-256 fingerprint of the installed host's TLS certificate."
                            ),
                        },
                    },
                },
                ["hostFolder"] = Text(
                    Computers,
                    "Host to copy",
                    "The folder of the host the server copies to computers. The one beside the server when empty.",
                    path: true
                ),
                ["hostKey"] = Text(
                    Computers,
                    "Lab key",
                    "The key of the hosts installed on the computers (Unison.Host-Setup.exe). A run uses the installed host of a computer that answers with it as it is, and copies a host over SSH to the others. Empty: every run copies its hosts.",
                    shared: true
                ),
                ["vms"] = new JsonObject
                {
                    ["type"] = new JsonArray("array", "null"),
                    ["title"] = "Pools",
                    ["description"] = "Each pool starts fresh copies of one template, for runs or for people to get by hand.",
                    ["x-category"] = Machines,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["title"] = "Pool",
                        ["additionalProperties"] = false,
                        ["required"] = new JsonArray("name", "template"),
                        ["properties"] = new JsonObject
                        {
                            ["name"] = Text(null, "Name", "How setups and people name the pool.", required: true),
                            ["template"] = Text(null, "Template", "The folder a template was built into.", required: true, path: true),
                            ["provider"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["title"] = "Provider",
                                ["description"] =
                                    "What runs the machines. qemu: QEMU installed on the server's computer, nothing else (no administrator rights). "
                                    + "hyperv: Windows with Hyper-V turned on, the server's user in Hyper-V Administrators, and the template's disk converted to VHDX "
                                    + "(unison vm vhdx). "
                                    + "libvirt: libvirt domains on the server's computer (virsh, passt), shown in virt-manager and Cockpit. "
                                    + "proxmox: linked clones on Proxmox VE through its API, of a template imported once (unison vm proxmox-import); "
                                    + "its token's secret is stored with unison vm proxmox-secret.",
                                ["enum"] = new JsonArray("qemu", "hyperv", "libvirt", "proxmox"),
                                ["default"] = "qemu",
                            },
                            ["switch"] = Text(
                                null,
                                "Hyper-V switch",
                                "Hyper-V only: the virtual switch its machines join. Hyper-V's Default Switch when empty."
                            ),
                            ["connection"] = Text(
                                null,
                                "Connection",
                                "libvirt: the connection URI, qemu:///system when empty. Proxmox: its API's address, such as https://pve.example:8006."
                            ),
                            ["node"] = Text(
                                null,
                                "Proxmox node",
                                "Proxmox only: the node its machines run on, where the template was imported."
                            ),
                            ["token"] = Text(
                                null,
                                "Proxmox API token",
                                "Proxmox only: the token signed in with, user@realm!name. Its secret is stored apart (unison vm proxmox-secret), never here."
                            ),
                            ["fingerprint"] = Text(
                                null,
                                "Proxmox certificate",
                                "Proxmox only: the SHA-256 fingerprint of its API's certificate, trusted as it is. An authority the server's computer trusts when empty."
                            ),
                            ["memoryMb"] = Number(null, "Memory (MB)", "Memory of each machine.", 512, 1_048_576, 4096),
                            ["cpus"] = Number(null, "Processors", "Processors of each machine.", 1, 256, 2),
                            ["max"] = Number(null, "At most", "How many of its machines may run at once.", 0, 256, 2),
                            ["program"] = Text(
                                null,
                                "Provider's folder",
                                "The folder of the provider's programs, when they are not on the path.",
                                path: true
                            ),
                            ["runsOnly"] = Switch(null, "For runs only", "People cannot get its machines by hand.", false),
                            ["diskGb"] = new JsonObject
                            {
                                ["type"] = new JsonArray("integer", "null"),
                                ["title"] = "Disk (GB)",
                                ["description"] =
                                    "The size of each machine's disk; the template's own when empty. A larger disk is grown, and its last partition with it.",
                                ["minimum"] = 16,
                                ["maximum"] = 2048,
                            },
                        },
                    },
                },
                ["apps"] = new JsonObject
                {
                    ["type"] = new JsonArray("array", "null"),
                    ["title"] = "Apps",
                    ["description"] = "Apps the server copies to the computers of every run, besides those its test suite carries.",
                    ["x-category"] = Apps,
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["title"] = "App",
                        ["additionalProperties"] = false,
                        ["required"] = new JsonArray("name", "folder", "executable", "arguments"),
                        ["properties"] = new JsonObject
                        {
                            ["name"] = Text(null, "Name", "How tests name the app.", required: true),
                            ["folder"] = Text(null, "Folder", "The folder copied to the computers.", required: true, path: true),
                            ["executable"] = Text(null, "Program", "The program to start, within the folder.", required: true),
                            ["arguments"] = new JsonObject
                            {
                                ["type"] = "array",
                                ["title"] = "Arguments",
                                ["description"] = "What it is started with.",
                                ["items"] = new JsonObject { ["type"] = "string", ["title"] = "Argument" },
                                ["default"] = new JsonArray(),
                            },
                        },
                    },
                },
                ["pushAppleKey"] = Text(
                    Notifications,
                    "Apple key",
                    "The push key (.p8) of the Apple developer team that signs the Studio for iPhone and iPad. With its identifier, the team and the bundle, the server tells iPhones and iPads when runs end, through Apple's push service: it then reaches api.push.apple.com.",
                    shared: true,
                    path: true
                ),
                ["pushAppleKeyId"] = Text(
                    Notifications,
                    "Apple key's identifier",
                    "The key's identifier, as Apple's developer site shows it.",
                    shared: true
                ),
                ["pushAppleTeam"] = Text(Notifications, "Apple team", "The team's identifier.", shared: true),
                ["pushAppleTopic"] = Text(
                    Notifications,
                    "Apple bundle",
                    "The Studio's bundle identifier on iPhone and iPad.",
                    shared: true
                ),
                ["pushAppleSandbox"] = Switch(
                    Notifications,
                    "Apple development builds",
                    "The Studio on iPhone and iPad is a development build: it is told through Apple's sandbox.",
                    false,
                    shared: true
                ),
                ["pushFirebase"] = Text(
                    Notifications,
                    "Firebase account",
                    "The key file (JSON) of a Firebase service account of the project the Studio for Android is built with. The server then tells Android devices when runs end, through Firebase Cloud Messaging: it reaches oauth2.googleapis.com and fcm.googleapis.com.",
                    shared: true,
                    path: true
                ),
                ["pushContact"] = Text(
                    Notifications,
                    "Contact for browsers",
                    "Who the browsers' push services may contact about the server's messages: a mailto: or https: address. Apple's needs one. Browsers are told when runs end through their makers' push services.",
                    shared: true
                ),
                ["pushProxy"] = Text(
                    Notifications,
                    "Proxy",
                    "The proxy the server reaches push services through, such as http://proxy:8080. The system's when empty.",
                    shared: true,
                    restart: true
                ),
                ["local"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["title"] = "Local",
                    ["description"] =
                        "It serves only its own user on its own computer. Set when it is made; it cannot change while it runs.",
                    ["default"] = false,
                    ["readOnly"] = true,
                    ["x-hidden"] = true,
                },
            },
        };

    private static JsonObject Text(
        string? category,
        string title,
        string description,
        bool shared = false,
        bool restart = false,
        bool required = false,
        bool path = false
    )
    {
        JsonObject field = new()
        {
            ["type"] = required ? "string" : new JsonArray("string", "null"),
            ["title"] = title,
            ["description"] = description,
        };
        return Mark(field, category, shared, restart, path);
    }

    private static JsonObject Number(
        string? category,
        string title,
        string description,
        int minimum,
        int maximum,
        int @default,
        bool restart = false
    )
    {
        JsonObject field = new()
        {
            ["type"] = "integer",
            ["title"] = title,
            ["description"] = description,
            ["minimum"] = minimum,
            ["maximum"] = maximum,
            ["default"] = @default,
        };
        return Mark(field, category, false, restart, false);
    }

    private static JsonObject Switch(
        string? category,
        string title,
        string description,
        bool? @default,
        bool shared = false,
        string? warning = null,
        bool warnWhen = false
    )
    {
        JsonObject field = new()
        {
            ["type"] = new JsonArray("boolean", "null"),
            ["title"] = title,
            ["description"] = description,
        };
        if (@default is { } value)
            field["default"] = value;
        if (warning is not null)
        {
            field["x-warning"] = warning;
            field["x-warnWhen"] = warnWhen;
        }
        return Mark(field, category, shared, false, false);
    }

    private static JsonObject With(this JsonObject field, string key, JsonNode? value)
    {
        field[key] = value;
        return field;
    }

    private static JsonObject Mark(JsonObject field, string? category, bool shared, bool restart, bool path)
    {
        if (category is not null)
            field["x-category"] = category;
        if (shared)
            field["x-shared"] = true;
        if (restart)
            field["x-restart"] = true;
        if (path)
            field["x-path"] = true;
        return field;
    }
}
