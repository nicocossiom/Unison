using Unison.Protocol;
using StreamJsonRpc;

namespace Unison.Endpoint.Avalonia;

/// <summary>A call that cannot be done, said back to the driver with one of <see cref="ErrorCodes"/>.</summary>
public sealed class AutomationException : LocalRpcException
{
    /// <summary>A call that cannot be done for this reason.</summary>
    public AutomationException(int code, string message)
        : base(message) => ErrorCode = code;

    /// <summary>Why, as one of <see cref="ErrorCodes"/>.</summary>
    public int Code => ErrorCode;

    internal static AutomationException NotFound(string message) => new(ErrorCodes.NotFound, message);

    internal static AutomationException NotReady(string message) => new(ErrorCodes.NotReady, message);

    internal static AutomationException NotSupported(string message) => new(ErrorCodes.NotSupported, message);

    internal static AutomationException Timeout(string message) => new(ErrorCodes.Timeout, message);

    internal static AutomationException BadArgument(string message) => new(ErrorCodes.BadArgument, message);
}
