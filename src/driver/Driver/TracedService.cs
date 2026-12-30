using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Unison.Protocol;

namespace Unison.Driver;

/// <summary>
/// A proxy of an app's own service that writes each call into the session's timeline: the service and method, its
/// arguments, how long it took and how it ended.
/// </summary>
public class TracedService<T> : DispatchProxy
    where T : class
{
    private static readonly MethodInfo Awaiting = typeof(TracedService<T>).GetMethod(
        nameof(AwaitResultAsync),
        BindingFlags.NonPublic | BindingFlags.Instance
    )!;

    private T _inner = null!;
    private AutomatedApp _app = null!;
    private string _prefix = "";

    internal static T Wrap(T inner, AutomatedApp app, string prefix)
    {
        T proxy = Create<T, TracedService<T>>();
        TracedService<T> traced = (TracedService<T>)(object)proxy;
        traced._inner = inner;
        traced._app = app;
        traced._prefix = prefix;
        return proxy;
    }

    /// <inheritdoc/>
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null)
            return null;
        string text = Describe(method, args ?? []);
        DateTimeOffset started = DateTimeOffset.Now;
        object? result;
        try
        {
            result = method.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
        {
            Done(text, started, inner);
            throw inner;
        }
        if (result is not Task task)
        {
            Done(text, started, null);
            return result;
        }
        Type type = method.ReturnType;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            return Awaiting.MakeGenericMethod(type.GetGenericArguments()[0]).Invoke(this, [task, text, started]);
        return AwaitAsync(task, text, started);
    }

    private async Task<TResult> AwaitResultAsync<TResult>(Task task, string text, DateTimeOffset started)
    {
        try
        {
            TResult result = await ((Task<TResult>)task).ConfigureAwait(false);
            Done(text, started, null);
            return result;
        }
        catch (Exception exception)
        {
            Done(text, started, exception);
            throw;
        }
    }

    private async Task AwaitAsync(Task task, string text, DateTimeOffset started)
    {
        try
        {
            await task.ConfigureAwait(false);
            Done(text, started, null);
        }
        catch (Exception exception)
        {
            Done(text, started, exception);
            throw;
        }
    }

    private void Done(string text, DateTimeOffset started, Exception? failure) =>
        _app.Session.Record(_app, started, TimelineKind.Action, text, DateTimeOffset.Now - started, failure?.Message);

    private string Describe(MethodInfo method, object?[] args)
    {
        string name = method.Name.EndsWith("Async", StringComparison.Ordinal)
            ? method.Name.Substring(0, method.Name.Length - 5)
            : method.Name;
        List<string> shown = [];
        ParameterInfo[] parameters = method.GetParameters();
        for (int i = 0; i < args.Length && i < parameters.Length; i++)
        {
            if (args[i] is CancellationToken)
                continue;
            if (parameters[i].HasDefaultValue && Equals(args[i], parameters[i].DefaultValue))
                continue;
            string value = args[i] is null ? "null" : System.Text.Json.JsonSerializer.Serialize(args[i], Rpc.JsonOptions());
            shown.Add($"{parameters[i].Name}={(value.Length > 120 ? value.Substring(0, 117) + "..." : value)}");
        }
        return shown.Count == 0 ? $"{_prefix}.{name}" : $"{_prefix}.{name} {string.Join(" ", shown.Where(each => each.Length > 0))}";
    }
}
