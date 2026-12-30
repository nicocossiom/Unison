using System;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;
using Unison.Protocol;

namespace Unison.Endpoint.Avalonia;

/// <summary>A step of a drop as Avalonia's raw input has it.</summary>
internal enum DropStep
{
    Enter = 0,
    Over = 1,
    Leave = 2,
    Drop = 3,
}

/// <summary>
/// Drag and drop without the mouse. A drop from another program is the raw drag events Windows' drag and drop gives a
/// top level; a drag the app starts itself (<c>DragDrop.DoDragDropAsync</c>) while the endpoint's pointer is pressed is
/// Avalonia's own in-process drag, which follows that pointer, instead of the system's, which follows the person's.
/// </summary>
/// <remarks>
/// Avalonia keeps these out of its reference assemblies: its raw drag event, its drag device, the in-process drag
/// source and the locator the platform's drag source is found in are reached by reflection.
/// </remarks>
internal static class InAppDrags
{
    private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)]
    private static readonly Type DragEventType = Type.GetType("Avalonia.Input.Raw.RawDragEvent, Avalonia.Base", true)!;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields)]
    private static readonly Type DeviceType = Type.GetType("Avalonia.Input.DragDropDevice, Avalonia.Base", true)!;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
    private static readonly Type InProcessType = Type.GetType("Avalonia.Platform.InProcessDragSource, Avalonia.Controls", true)!;

    [DynamicallyAccessedMembers(
        DynamicallyAccessedMemberTypes.PublicProperties
            | DynamicallyAccessedMemberTypes.NonPublicProperties
            | DynamicallyAccessedMemberTypes.NonPublicFields
    )]
    private static readonly Type LocatorType = Type.GetType("Avalonia.AvaloniaLocator, Avalonia.Base", true)!;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)]
    private static readonly Type StepType = Type.GetType("Avalonia.Input.Raw.RawDragEventType, Avalonia.Base", true)!;

    /// <summary>A raw drag event of a step at a point of an input root.</summary>
    public static RawInputEventArgs DragEvent(
        DropStep step,
        object root,
        Point at,
        IDataTransfer data,
        DragDropEffects allowed,
        RawInputModifiers modifiers
    )
    {
        object device =
            DeviceType.GetField("Instance", Any)?.GetValue(null) ?? throw new MissingFieldException("DragDropDevice", "Instance");
        object type = Enum.ToObject(StepType, (int)step);
        foreach (ConstructorInfo constructor in DragEventType.GetConstructors())
        {
            if (constructor.GetParameters().Length == 7)
                return (RawInputEventArgs)constructor.Invoke([device, type, root, at, data, allowed, modifiers]);
        }
        throw new MissingMethodException("RawDragEvent", ".ctor");
    }

    /// <summary>The effect the app chose for a raw drag event it handled.</summary>
    public static DragDropEffects EffectsOf(RawInputEventArgs args) =>
        DragEventType.GetProperty("Effects")?.GetValue(args) is DragDropEffects effects ? effects : DragDropEffects.None;

    /// <summary>
    /// Until disposed, a drag the app starts is Avalonia's in-process one, driven by the raw pointer input the app gets.
    /// Where Avalonia is not as expected, nothing changes. On the UI thread.
    /// </summary>
    public static IDisposable Take()
    {
        try
        {
            object locator =
                LocatorType.GetProperty("CurrentMutable", Any)?.GetValue(null)
                ?? throw new MissingMemberException("AvaloniaLocator", "CurrentMutable");
            if (LocatorType.GetField("_registry", Any)?.GetValue(locator) is not IDictionary registry)
                return Nothing.Instance;
            Type key = typeof(IPlatformDragSource);
            object? before = registry.Contains(key) ? registry[key] : null;
            object source = Activator.CreateInstance(InProcessType)!;
            registry[key] = new Func<object?>(() => source);
            return new Restore(registry, key, before);
        }
        catch (Exception exception) when (exception is MemberAccessException or TargetInvocationException or InvalidCastException)
        {
            return Nothing.Instance;
        }
    }

    private sealed class Restore(IDictionary registry, Type key, object? before) : IDisposable
    {
        public void Dispose()
        {
            if (before is null)
                registry.Remove(key);
            else
                registry[key] = before;
        }
    }

    private sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();

        public void Dispose() { }
    }
}

/// <summary>A drop from another program on a point of a control.</summary>
internal static class Dropping
{
    private const DragDropEffects Every = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;

    /// <summary>The data of a drop: files and folders of the app's computer, text, the app's own formats.</summary>
    public static async Task<DataTransfer> DataOfAsync(TopLevel top, DropData drop)
    {
        DataTransfer data = new();
        foreach (string path in drop.Files ?? [])
        {
            IStorageItem item =
                (IStorageItem?)await top.StorageProvider.TryGetFileFromPathAsync(path).ConfigureAwait(true)
                ?? await top.StorageProvider.TryGetFolderFromPathAsync(path).ConfigureAwait(true)
                ?? throw AutomationException.BadArgument($"\"{path}\" is not a file or folder of the app's computer.");
            data.Add(DataTransferItem.CreateFile(item));
        }
        if (drop.Text is { } text)
            data.Add(DataTransferItem.CreateText(text));
        foreach ((string name, string value) in drop.Formats ?? new System.Collections.Generic.Dictionary<string, string>())
        {
            DataTransferItem item = new();
            item.Set(DataFormat.CreateStringApplicationFormat(name), value);
            data.Add(item);
        }
        return data;
    }

    /// <summary>
    /// The drop at a point of a top level: the drag enters and moves over the control there; when it takes it, it drops,
    /// else the drag leaves and the drop fails. On the UI thread.
    /// </summary>
    public static async Task DropAsync(RawInput raw, TopLevel top, Point at, DropData drop, string where)
    {
        using DataTransfer data = await DataOfAsync(top, drop).ConfigureAwait(true);
        raw.DragStep(top, DropStep.Enter, at, data, Every);
        DragDropEffects effect = raw.DragStep(top, DropStep.Over, at, data, Every);
        if (effect == DragDropEffects.None)
        {
            raw.DragStep(top, DropStep.Leave, at, data, Every);
            throw AutomationException.NotSupported($"{where} does not take this drop.");
        }
        raw.DragStep(top, DropStep.Drop, at, data, Every);
    }
}
