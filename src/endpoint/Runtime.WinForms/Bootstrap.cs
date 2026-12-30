using System;
using Unison.Endpoint.WinForms;
using Unison.Protocol;
#if NET48
using Unison.Adapters.FormsEx;
#endif

namespace Unison.Runtime.WinForms;

public static class Bootstrap
{
    // Loader contract v1. Keep all endpoint types on this side of the boundary.
    public static bool Start(string? appName)
    {
        const string enabled = ProtocolInfo.EnabledVariable;
        string? previous = Environment.GetEnvironmentVariable(enabled);
        bool fallback = !AutomationEndpoint.Requested;
        bool started = false;
        try
        {
            if (fallback)
                Environment.SetEnvironmentVariable(enabled, "1");
            started = AutomationEndpoint.Start(new EndpointOptions { AppName = appName }, endpoint =>
            {
#if NET48
                FormsExAdapters.Register(endpoint.Adapters);
#endif
            }) != null;
            return started;
        }
        finally
        {
            // Keep normal inheritance, including an explicit opt-out for children.
            if (fallback && (!started || !string.IsNullOrWhiteSpace(previous)))
                Environment.SetEnvironmentVariable(enabled, previous);
        }
    }
}
